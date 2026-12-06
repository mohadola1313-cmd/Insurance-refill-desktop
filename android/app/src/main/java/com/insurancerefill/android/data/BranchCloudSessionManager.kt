package com.insurancerefill.android.data

import android.content.Context
import java.io.File
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.UUID
import org.json.JSONObject

data class BranchCloudSession(
    val branch: String,
    val sessionId: String,
    val deviceId: String,
    val fencingToken: Long,
    val accessToken: String,
    val driveFolderId: String,
    val baseCloudVersion: String,
    val localSession: BranchDatabaseSession?,
    val preparedRemoteSnapshot: PreparedSnapshot?,
    val recoveryRequired: Boolean,
    val localConflict: Boolean,
    val dirty: Boolean
) {
    val readyForWork: Boolean get() = localSession != null && !recoveryRequired && !localConflict
}

/**
 * Orchestrates the lease -> download -> verify -> local-open path and the
 * checkpoint -> immutable upload -> server hash verification -> commit -> release path.
 *
 * This service never stores OAuth access tokens or session leases on disk.
 */
class BranchCloudSessionManager(
    context: Context,
    private val repository: BranchDatabaseRepository,
    private val coordinator: BranchSessionCoordinatorClient,
    private val drive: GoogleDriveRestClient = GoogleDriveRestClient(),
    private val packageReader: SnapshotPackageReader = SnapshotPackageReader(),
    private val packageBuilder: BranchSnapshotPackageBuilder = BranchSnapshotPackageBuilder()
) {
    private val appContext = context.applicationContext
    private val stagingDirectory = File(appContext.cacheDir, "branch-cloud-staging")
    private val recoveryDirectory = File(appContext.filesDir, "branch-recovery")

    fun acquire(accessToken: String, branch: String, deviceId: String): BranchCloudSession {
        require(branch.matches(Regex("[A-Za-z0-9_-]{1,32}"))) { "Branch ID is invalid." }
        val sessionId = UUID.randomUUID().toString()
        val response = coordinator.acquire(accessToken, branch, sessionId, deviceId)
        val result = response.getJSONObject("result")
        val lease = result.getJSONObject("lease")
        val fencingToken = lease.getLong("fencingToken")
        var stagedPrepared: PreparedSnapshot? = null
        try {
            val folderId = result.optString("driveFolderId")
            check(folderId.isNotBlank()) { "The Admin-owned Drive folder is not configured for this branch." }
            val snapshotJson = result.optJSONObject("snapshot")
            val prepared = snapshotJson?.let { downloadAndPrepare(accessToken, branch, it) }
            stagedPrepared = prepared
            val recoveryRequired = result.optJSONObject("recovery")?.optBoolean("required", false) == true

            // An expired dirty lease always requires an explicit recovery decision,
            // even when no cloud snapshot has ever been committed.
            if (recoveryRequired) {
                check(snapshotJson != null || repository.hasLocalDatabase(branch)) {
                    "Recovery is required, but neither a committed cloud snapshot nor a local recovery database exists. Admin intervention is required."
                }
                return BranchCloudSession(branch, sessionId, deviceId, fencingToken, accessToken,
                    folderId, snapshotJson?.optString("version").orEmpty(), null, prepared, true, false, false)
            }

            if (snapshotJson == null && !repository.hasLocalDatabase(branch)) {
                throw IllegalStateException("No cloud snapshot or local branch database exists. An Admin must provision the branch first.")
            }

            if (snapshotJson == null) {
                val localHash = repository.checkpointAndHashLocalDatabase(branch, recoveryDirectory)
                val local = repository.openExistingBranchDatabase(branch)
                try {
                    coordinator.markDirty(accessToken, branch, sessionId, deviceId, fencingToken, localHash)
                } catch (error: Exception) {
                    local.close()
                    throw error
                }
                return BranchCloudSession(branch, sessionId, deviceId, fencingToken, accessToken,
                    folderId, "", local, null, false, false, true)
            }

            if (!repository.hasLocalDatabase(branch)) {
                val local = repository.openFromValidatedSnapshot(prepared!!.file, branch)
                prepared.file.delete()
                return BranchCloudSession(branch, sessionId, deviceId, fencingToken, accessToken,
                    folderId, snapshotJson.optString("version"), local, null, false, false, false)
            }

            val localHash = try { repository.checkpointAndHashLocalDatabase(branch, recoveryDirectory) } catch (_: Exception) { "" }
            if (localHash != prepared!!.databaseSha256) {
                return BranchCloudSession(branch, sessionId, deviceId, fencingToken, accessToken,
                    folderId, snapshotJson.optString("version"), null, prepared, false, true, false)
            }
            val local = repository.openExistingBranchDatabase(branch)
            prepared.file.delete()
            return BranchCloudSession(branch, sessionId, deviceId, fencingToken, accessToken,
                folderId, snapshotJson.optString("version"), local, null, false, false, false)
        } catch (error: Exception) {
            stagedPrepared?.file?.delete()
            // No dirty state is recorded until a usable local DB is open. Therefore
            // an initialization failure can safely release the just-acquired lease.
            try {
                coordinator.release(accessToken, branch, sessionId, deviceId, fencingToken)
            } catch (_: Exception) {
                // If the coordinator is unreachable, its server-side lease expires.
            }
            throw error
        }
    }

    fun resolveConflict(session: BranchCloudSession, choice: String): BranchCloudSession {
        require(choice == "keep-local" || choice == "restore-cloud")
        if (choice == "restore-cloud") {
            val prepared = session.preparedRemoteSnapshot
                ?: throw IllegalStateException("No verified cloud snapshot is available for recovery.")
            if (repository.hasLocalDatabase(session.branch)) {
                repository.replaceFromValidatedSnapshot(prepared.file, session.branch, recoveryDirectory)
            } else {
                repository.openFromValidatedSnapshot(prepared.file, session.branch).close()
            }
        }
        if (choice == "keep-local") {
            check(repository.hasLocalDatabase(session.branch)) { "No local database is available to keep." }
            val localHash = repository.checkpointAndHashLocalDatabase(session.branch, recoveryDirectory)
            if (session.recoveryRequired) {
                coordinator.resolveRecovery(session.accessToken, session.branch, session.sessionId,
                    session.deviceId, session.fencingToken, choice, localHash)
            } else {
                coordinator.resolveLocalConflict(session.accessToken, session.branch, session.sessionId,
                    session.deviceId, session.fencingToken, choice, localHash)
            }
            val local = repository.openExistingBranchDatabase(session.branch)
            session.preparedRemoteSnapshot?.file?.delete()
            return session.copy(localSession = local, preparedRemoteSnapshot = null, recoveryRequired = false, localConflict = false, dirty = true)
        }
        if (session.recoveryRequired) {
            coordinator.resolveRecovery(session.accessToken, session.branch, session.sessionId,
                session.deviceId, session.fencingToken, choice)
        } else {
            coordinator.resolveLocalConflict(session.accessToken, session.branch, session.sessionId,
                session.deviceId, session.fencingToken, choice)
        }
        val local = repository.openExistingBranchDatabase(session.branch)
        session.preparedRemoteSnapshot?.file?.delete()
        return session.copy(localSession = local, preparedRemoteSnapshot = null, recoveryRequired = false, localConflict = false, dirty = false)
    }

    /** Must be called before any local database mutation, not after it. */
    fun markDirty(session: BranchCloudSession): BranchCloudSession {
        check(session.readyForWork) { "Branch session is not ready for local work." }
        coordinator.markDirty(session.accessToken, session.branch, session.sessionId,
            session.deviceId, session.fencingToken)
        return session.copy(dirty = true)
    }

    fun heartbeat(session: BranchCloudSession): BranchCloudSession {
        coordinator.heartbeat(session.accessToken, session.branch, session.sessionId,
            session.deviceId, session.fencingToken)
        return session
    }

    fun uploadAndCommit(session: BranchCloudSession, updatedBy: String): BranchCloudSession {
        check(session.readyForWork) { "Branch session is not ready for synchronization." }
        check(session.dirty) { "There are no registered local changes to upload." }
        val local = session.localSession!!
        var built: BuiltBranchSnapshot? = null
        try {
            built = packageBuilder.build(local, stagingDirectory)
            val latestState = coordinator.request(
                session.accessToken, "state", JSONObject().put("branch", session.branch)
            ).optJSONObject("state")
            val committedPointer = latestState?.optJSONObject("snapshot")
            if (committedPointer != null &&
                committedPointer.optString("sha256") == built.sha256 &&
                committedPointer.optLong("fencingToken") == session.fencingToken) {
                // The previous commit may have succeeded even if its HTTP response
                // was lost. Reconcile by the immutable package hash and fence.
                val reopened = repository.openExistingBranchDatabase(session.branch)
                return session.copy(
                    baseCloudVersion = committedPointer.getString("version"),
                    localSession = reopened,
                    dirty = false,
                    preparedRemoteSnapshot = null
                )
            }
            // Reassert dirty state before attempting the immutable upload. This is
            // safe on retries and repairs a client/server dirty-state disagreement.
            coordinator.markDirty(
                session.accessToken, session.branch, session.sessionId, session.deviceId, session.fencingToken, built.databaseSha256
            )
            val bytes = built.packageFile.readBytes()
            val version = DateTimeFormatter.ofPattern("yyyyMMddHHmmssSSS")
                .withZone(ZoneOffset.UTC).format(Instant.now()) + "-" + UUID.randomUUID().toString().take(8)
            val operationId = UUID.randomUUID().toString()
            val uploaded = drive.uploadImmutableSnapshot(
                session.accessToken, session.driveFolderId, session.branch,
                version, updatedBy, bytes
            )
            // The coordinator independently reads the Drive object and verifies
            // folder ownership, exact size and SHA-256 before moving its pointer.
            coordinator.commitUpload(
                session.accessToken, session.branch, session.sessionId, session.deviceId,
                session.fencingToken, session.baseCloudVersion, version, operationId, uploaded
            )
            val reopened = repository.openExistingBranchDatabase(session.branch)
            return session.copy(
                baseCloudVersion = version,
                localSession = reopened,
                dirty = false,
                preparedRemoteSnapshot = null
            )
        } catch (error: Exception) {
            // The builder normally closes SQLite before copying. If packaging or
            // upload fails, retain the original DB and return a usable handle.
            val reopened = try {
                if (local.database.isOpen) local else repository.openExistingBranchDatabase(session.branch)
            } catch (_: Exception) { null }
            throw BranchCloudSyncException(
                "Cloud upload/commit failed. The local database was retained; retry is safe.",
                reopened,
                error
            )
        } finally {
            built?.packageFile?.delete()
        }
    }

    fun release(session: BranchCloudSession) {
        session.localSession?.checkpointAndCloseForSnapshot()
        try {
            coordinator.release(session.accessToken, session.branch, session.sessionId,
                session.deviceId, session.fencingToken)
        } catch (error: Exception) {
            val reopened = try { repository.openExistingBranchDatabase(session.branch) } catch (_: Exception) { null }
            throw BranchCloudReleaseException(
                "Branch release was rejected. The local database remains on this device; retry release or recover the session.",
                reopened,
                error
            )
        }
    }

    private fun downloadAndPrepare(accessToken: String, branch: String, pointer: JSONObject): PreparedSnapshot {
        val remote = DriveSnapshotObject(
            fileId = pointer.getString("driveFileId"),
            branch = branch,
            version = pointer.getString("version"),
            sha256 = pointer.getString("sha256"),
            sizeBytes = pointer.getLong("sizeBytes")
        )
        val packageFile = drive.downloadVerifiedSnapshot(accessToken, remote, stagingDirectory)
        return try {
            val prepared = packageReader.prepare(packageFile, stagingDirectory)
            if (prepared.file != packageFile) packageFile.delete()
            prepared
        } catch (error: Exception) {
            packageFile.delete()
            throw error
        }
    }
}

class BranchCloudSyncException(
    message: String,
    val reopenedLocalSession: BranchDatabaseSession?,
    cause: Throwable
) : IllegalStateException(message, cause)

class BranchCloudReleaseException(
    message: String,
    val reopenedLocalSession: BranchDatabaseSession?,
    cause: Throwable
) : IllegalStateException(message, cause)
