package com.insurancerefill.android.data

import java.io.File
import java.security.MessageDigest
import java.util.UUID
import java.util.zip.GZIPOutputStream

data class BuiltBranchSnapshot(
    val packageFile: File,
    val sha256: String,
    val sizeBytes: Long,
    val databaseSha256: String
)

/**
 * Produces the immutable Desktop-compatible gzip package from the branch-bound
 * local database. It checkpoints and closes the SQLite session first; callers
 * must reopen the local session after the upload completes.
 */
class BranchSnapshotPackageBuilder(
    private val inspector: DesktopSnapshotInspector = DesktopSnapshotInspector(),
    private val maxPackageBytes: Long = 10L * 1024 * 1024,
    private val maxDatabaseBytes: Long = 250L * 1024 * 1024
) {
    fun build(session: BranchDatabaseSession, stagingDirectory: File): BuiltBranchSnapshot {
        require(!session.database.inTransaction()) { "Cannot package a branch database during an active transaction." }
        val databaseFile = session.databaseFile
        require(databaseFile.isFile && databaseFile.length() in 1..maxDatabaseBytes) {
            "Local branch database is missing, empty or exceeds the 250 MB safety limit."
        }
        val beforeHash = sha256(databaseFile)
        session.checkpointAndCloseForSnapshot()
        check(!File(databaseFile.absolutePath + "-wal").exists() &&
            !File(databaseFile.absolutePath + "-shm").exists()) {
            "SQLite sidecars remain; cloud snapshot creation was aborted."
        }
        check(sha256(databaseFile) == beforeHash) {
            "Local database bytes changed during checkpoint; snapshot creation was aborted."
        }
        val inspection = inspector.inspect(databaseFile, session.branch)
        check(inspection.canRead) { "Local snapshot failed Desktop schema or branch-isolation checks: ${inspection.message}" }
        if (!stagingDirectory.exists()) check(stagingDirectory.mkdirs())
        val rawCopy = File(stagingDirectory, "branch-${session.branch}-${UUID.randomUUID()}.db")
        val packageFile = File(stagingDirectory, "branch-${session.branch}-${UUID.randomUUID()}.db.gz")
        try {
            databaseFile.inputStream().use { input -> rawCopy.outputStream().use { output -> input.copyTo(output) } }
            check(sha256(rawCopy) == beforeHash) { "Staged SQLite copy failed SHA-256 verification." }
            val stagedInspection = inspector.inspect(rawCopy, session.branch)
            check(stagedInspection.canRead) { "Staged SQLite copy failed branch validation." }
            rawCopy.inputStream().buffered().use { input ->
                packageFile.outputStream().buffered().use { fileOutput ->
                    GZIPOutputStream(fileOutput).use { gzip -> input.copyTo(gzip) }
                }
            }
            val size = packageFile.length()
            require(size in 1..maxPackageBytes) {
                "Compressed branch snapshot exceeds the 10 MB cloud safety limit."
            }
            return BuiltBranchSnapshot(packageFile, sha256(packageFile), size, beforeHash)
        } catch (error: Exception) {
            packageFile.delete()
            throw error
        } finally {
            rawCopy.delete()
        }
    }

    private fun sha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().buffered().use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val count = input.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }
}
