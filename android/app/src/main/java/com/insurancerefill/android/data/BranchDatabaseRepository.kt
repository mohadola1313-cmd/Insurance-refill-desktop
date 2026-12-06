package com.insurancerefill.android.data

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteConstraintException
import java.io.File
import java.nio.file.Files
import java.security.MessageDigest
import java.util.UUID

/**
 * Creates an app-private writable copy of a validated Desktop snapshot.
 *
 * The supplied snapshot is never opened writable or modified. Existing local
 * branch databases are never silently replaced by this bootstrap operation.
 */
class BranchDatabaseRepository(
    context: android.content.Context,
    private val inspector: DesktopSnapshotInspector = DesktopSnapshotInspector()
) {
    private val appContext = context.applicationContext

    fun hasLocalDatabase(expectedBranch: String): Boolean {
        val branch = normalizeBranch(expectedBranch)
        val target = appContext.getDatabasePath(databaseName(branch))
        return target.isFile || sidecarFiles(target).any(File::exists)
    }

    fun openExistingBranchDatabase(expectedBranch: String): BranchDatabaseSession {
        val branch = normalizeBranch(expectedBranch)
        val target = appContext.getDatabasePath(databaseName(branch))
        check(target.isFile) {
            if (sidecarFiles(target).any(File::exists)) {
                "Local SQLite WAL/SHM sidecars exist without the main database for branch $branch. Refusing snapshot bootstrap; local recovery is required."
            } else {
                "No local database exists for branch $branch."
            }
        }
        val inspection = inspector.inspect(target, branch)
        check(inspection.canRead) { "Local database rejected: ${inspection.message}" }
        val database = SQLiteDatabase.openDatabase(
            target.absolutePath,
            null,
            SQLiteDatabase.OPEN_READWRITE or SQLiteDatabase.NO_LOCALIZED_COLLATORS
        )
        database.setForeignKeyConstraintsEnabled(true)
        return BranchDatabaseSession(database, target, branch)
    }

    fun openFromValidatedSnapshot(snapshotFile: File, expectedBranch: String): BranchDatabaseSession {
        val branch = normalizeBranch(expectedBranch)
        val beforeHash = sha256(snapshotFile)
        val sourceInspection = inspector.inspect(snapshotFile, branch)
        check(sourceInspection.canRead) {
            "Snapshot rejected; local database was not created: ${sourceInspection.message}"
        }

        val target = appContext.getDatabasePath(databaseName(branch))
        check(!target.exists() && sidecarFiles(target).none(File::exists)) {
            "A local database or SQLite sidecar already exists for branch $branch. Refusing to overwrite or attach to existing local data."
        }
        val parent = target.parentFile ?: error("Private database directory is unavailable.")
        if (!parent.exists()) check(parent.mkdirs()) { "Could not create the private database directory." }

        val temporary = File(parent, "${target.name}.${UUID.randomUUID()}.tmp")
        var promoted = false
        try {
            snapshotFile.inputStream().use { input ->
                temporary.outputStream().use { output -> input.copyTo(output) }
            }
            check(sha256(snapshotFile) == beforeHash && sha256(temporary) == beforeHash) {
                "Snapshot changed while being copied; local database creation was aborted."
            }
            val copiedInspection = inspector.inspect(temporary, branch)
            check(copiedInspection.canRead) {
                "Copied snapshot failed validation; local database was not opened: ${copiedInspection.message}"
            }
            Files.move(temporary.toPath(), target.toPath())
            promoted = true

            val database = SQLiteDatabase.openDatabase(
                target.absolutePath,
                null,
                SQLiteDatabase.OPEN_READWRITE or SQLiteDatabase.NO_LOCALIZED_COLLATORS
            )
            database.setForeignKeyConstraintsEnabled(true)
            return BranchDatabaseSession(database, target, branch)
        } catch (error: Exception) {
            temporary.delete()
            if (promoted) target.delete()
            throw error
        }
    }

    /**
     * Recovers a local SQLite WAL after an abnormal process exit. The main DB
     * and any sidecars are copied to a retained recovery directory before SQLite
     * is opened and asked to checkpoint. The resulting DB is then re-inspected.
     */
    fun checkpointAndHashLocalDatabase(expectedBranch: String, recoveryDirectory: File): String {
        val branch = normalizeBranch(expectedBranch)
        val target = appContext.getDatabasePath(databaseName(branch))
        check(target.isFile) { "No local database exists for branch $branch." }
        val sidecars = sidecarFiles(target).filter(File::exists)
        if (sidecars.isNotEmpty()) {
            if (!recoveryDirectory.exists()) check(recoveryDirectory.mkdirs())
            val suffix = UUID.randomUUID().toString()
            val mainBackup = File(recoveryDirectory, "recovery-${branch}-${suffix}.db")
            target.inputStream().use { input -> mainBackup.outputStream().use { output -> input.copyTo(output) } }
            sidecars.forEach { sidecar ->
                val backup = File(recoveryDirectory, "recovery-${branch}-${suffix}${if (sidecar.name.endsWith("-wal")) ".wal" else ".shm"}")
                sidecar.inputStream().use { input -> backup.outputStream().use { output -> input.copyTo(output) } }
            }
            check(mainBackup.isFile && mainBackup.length() > 0) {
                "A local recovery copy could not be retained; SQLite recovery was not attempted."
            }
        }
        val database = SQLiteDatabase.openDatabase(
            target.absolutePath, null,
            SQLiteDatabase.OPEN_READWRITE or SQLiteDatabase.NO_LOCALIZED_COLLATORS
        )
        try {
            database.setForeignKeyConstraintsEnabled(true)
            database.rawQuery("PRAGMA integrity_check", null).use { cursor ->
                check(cursor.moveToFirst() && cursor.getString(0).equals("ok", ignoreCase = true)) {
                    "Local SQLite integrity check failed; recovery files were retained."
                }
            }
            val journalMode = database.rawQuery("PRAGMA journal_mode", null).use { cursor ->
                check(cursor.moveToFirst()) { "SQLite journal mode could not be read." }
                cursor.getString(0)
            }
            if (journalMode.equals("wal", ignoreCase = true)) {
                database.rawQuery("PRAGMA wal_checkpoint(TRUNCATE)", null).use { cursor ->
                    check(cursor.moveToFirst() && cursor.getInt(0) == 0) {
                        "SQLite WAL checkpoint is busy; recovery files were retained."
                    }
                }
                database.rawQuery("PRAGMA journal_mode=DELETE", null).use { cursor ->
                    check(cursor.moveToFirst() && cursor.getString(0).equals("delete", ignoreCase = true)) {
                        "SQLite could not finalize WAL recovery; recovery files were retained."
                    }
                }
            }
        } finally {
            database.close()
        }
        check(sidecarFiles(target).none(File::exists)) {
            "SQLite sidecars remain after recovery; local data was not replaced."
        }
        val inspection = inspector.inspect(target, branch)
        check(inspection.canRead) { "Recovered local database failed branch validation: ${inspection.message}" }
        return sha256(target)
    }

    fun localDatabaseSha256(expectedBranch: String): String {
        val branch = normalizeBranch(expectedBranch)
        val target = appContext.getDatabasePath(databaseName(branch))
        check(target.isFile) { "No local database exists for branch $branch." }
        check(sidecarFiles(target).none(File::exists)) {
            "SQLite WAL/SHM sidecars must be checkpointed before comparing a local snapshot."
        }
        return sha256(target)
    }

    /**
     * Replaces a local branch DB only after the incoming snapshot is validated.
     * A verified app-private recovery copy is retained before promotion.
     * The caller must close every session for this branch first.
     */
    fun replaceFromValidatedSnapshot(
        snapshotFile: File,
        expectedBranch: String,
        recoveryDirectory: File
    ): File {
        val branch = normalizeBranch(expectedBranch)
        val sourceHash = sha256(snapshotFile)
        val sourceInspection = inspector.inspect(snapshotFile, branch)
        check(sourceInspection.canRead) { "Cloud snapshot rejected: ${sourceInspection.message}" }
        val target = appContext.getDatabasePath(databaseName(branch))
        check(target.isFile) { "No existing local database is available to replace." }
        if (!recoveryDirectory.exists()) check(recoveryDirectory.mkdirs())
        val suffix = UUID.randomUUID().toString()
        val backup = File(recoveryDirectory, "before-cloud-restore-${branch}-${suffix}.db")
        val sidecarBackups = mutableListOf<Pair<File, File>>()
        val sidecars = sidecarFiles(target).filter(File::exists)
        val temporary = File(target.parentFile, "${target.name}.${suffix}.restore.tmp")
        var promoted = false
        try {
            target.inputStream().use { input -> backup.outputStream().use { output -> input.copyTo(output) } }
            check(sha256(backup) == sha256(target)) { "Local recovery backup verification failed; replacement was aborted." }
            sidecars.forEach { sidecar ->
                val backupFile = File(recoveryDirectory, "before-cloud-restore-${branch}-${suffix}${if (sidecar.name.endsWith("-wal")) ".wal" else ".shm"}")
                sidecar.inputStream().use { input -> backupFile.outputStream().use { output -> input.copyTo(output) } }
                check(sha256(backupFile) == sha256(sidecar)) { "SQLite sidecar recovery copy failed; replacement was aborted." }
                sidecarBackups += sidecar to backupFile
            }
            snapshotFile.inputStream().use { input -> temporary.outputStream().use { output -> input.copyTo(output) } }
            check(sha256(temporary) == sourceHash) { "Cloud snapshot changed during staging." }
            val stagedInspection = inspector.inspect(temporary, branch)
            check(stagedInspection.canRead) { "Staged cloud snapshot failed validation: ${stagedInspection.message}" }

            // The explicit restore choice authorizes replacing the local DB. Any
            // WAL/SHM bytes are first retained above and can be manually recovered.
            sidecars.forEach { check(it.delete() || !it.exists()) { "Could not detach SQLite sidecar; local database was not replaced." } }
            try {
                Files.move(
                    temporary.toPath(), target.toPath(),
                    java.nio.file.StandardCopyOption.ATOMIC_MOVE,
                    java.nio.file.StandardCopyOption.REPLACE_EXISTING
                )
            } catch (_: java.nio.file.AtomicMoveNotSupportedException) {
                Files.move(temporary.toPath(), target.toPath(), java.nio.file.StandardCopyOption.REPLACE_EXISTING)
            }
            promoted = true
            check(sha256(target) == sourceHash) { "Promoted local database hash mismatch; recovery files retained." }
            val promotedInspection = inspector.inspect(target, branch)
            check(promotedInspection.canRead) { "Promoted cloud snapshot failed validation; recovery files retained." }
            return backup
        } catch (error: Exception) {
            temporary.delete()
            if (promoted && backup.isFile) {
                try {
                    val rollback = File(target.parentFile, "${target.name}.${suffix}.rollback.tmp")
                    backup.inputStream().use { input -> rollback.outputStream().use { output -> input.copyTo(output) } }
                    Files.move(rollback.toPath(), target.toPath(), java.nio.file.StandardCopyOption.REPLACE_EXISTING)
                    sidecarBackups.forEach { (original, saved) ->
                        saved.inputStream().use { input -> original.outputStream().use { output -> input.copyTo(output) } }
                    }
                } catch (rollbackError: Exception) {
                    error.addSuppressed(rollbackError)
                }
            } else {
                // If promotion never happened, sidecars remain untouched unless
                // deletion had begun; restore any sidecar already detached.
                sidecarBackups.forEach { (original, saved) ->
                    if (!original.exists() && saved.exists()) {
                        try { saved.inputStream().use { input -> original.outputStream().use { output -> input.copyTo(output) } } }
                        catch (rollbackError: Exception) { error.addSuppressed(rollbackError) }
                    }
                }
            }
            throw error
        }
    }

    private fun normalizeBranch(value: String): String {
        val branch = value.trim()
        require(branch.matches(Regex("[A-Za-z0-9_-]{1,32}"))) { "Branch ID is invalid." }
        return branch
    }

    private fun sidecarFiles(database: File): List<File> =
        listOf(File(database.absolutePath + "-wal"), File(database.absolutePath + "-shm"))

    private fun databaseName(branch: String): String =
        "insurance_refill_branch_${branch.lowercase()}.db"

    private fun sha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }
}

/** A branch-bound handle. Every mutation is transactional and branch checked. */
class BranchDatabaseSession internal constructor(
    internal val database: SQLiteDatabase,
    val databaseFile: File,
    val branch: String
) : AutoCloseable {
    fun purchaseLineCount(): Long = database.rawQuery(
        "SELECT COUNT(*) FROM PurchaseLines WHERE Branch = ? COLLATE NOCASE;",
        arrayOf(branch)
    ).use { cursor ->
        check(cursor.moveToFirst())
        cursor.getLong(0)
    }

    fun invoiceLineCount(invoiceKey: String): Long = database.rawQuery(
        "SELECT COUNT(*) FROM PurchaseLines WHERE Branch = ? COLLATE NOCASE AND InvoiceKey = ?;",
        arrayOf(branch, invoiceKey)
    ).use { cursor ->
        check(cursor.moveToFirst())
        cursor.getLong(0)
    }

    /**
     * Inserts a new purchase line or updates the matching key without REPLACE.
     * UPDATE-then-INSERT preserves related override rows and their audit data.
     */
    fun upsertPurchaseLine(line: PurchaseLineRecord) {
        require(line.branch.equals(branch, ignoreCase = true)) {
            "Cross-branch write rejected: this session is bound to $branch."
        }
        require(line.purchaseLineKey.isNotBlank() && line.invoiceKey.isNotBlank()) {
            "Purchase line and invoice keys are required."
        }
        require(line.membershipId.isNotBlank() && line.fullTrxTime.isNotBlank() && line.itemCode.isNotBlank()) {
            "Purchase line identity fields are required."
        }
        require(line.purchaseLineKey == RefillRules.purchaseLineKey(
            line.membershipId, line.fullTrxTime, branch, line.itemCode
        )) { "Purchase line key does not match the Desktop 2.0.8 identity rule." }
        require(line.invoiceKey == RefillRules.invoiceKey(
            line.membershipId, line.fullTrxTime, branch
        )) { "Invoice key does not match the Desktop 2.0.8 identity rule." }

        database.beginTransaction()
        try {
            verifyBranchMetadata()
            val values = ContentValues().apply {
                put("PurchaseLineKey", line.purchaseLineKey)
                put("InvoiceKey", line.invoiceKey)
                put("MembershipId", line.membershipId.trim())
                put("FullTrxTime", line.fullTrxTime)
                put("Branch", branch)
                put("ItemCode", line.itemCode.trim().uppercase())
                put("Description", line.description)
                put("NphiesPayerCode", line.nphiesPayerCode)
                put("Quantity", line.quantity)
                put("PreNetValue", line.preNetValue)
                put("ReceiptNumber", line.receiptNumber)
                put("TrxMonth", line.trxMonth)
                put("TrxDate", line.trxDate)
                put("TrxTime", line.trxTime)
                put("LoyaltyName", line.loyaltyName)
                put("LoyaltyPhone", line.loyaltyPhone)
                put("SourceFile", line.sourceFile)
                put("IsMilk", if (line.isMilk) 1 else 0)
                put("AverageQuantity", line.averageQuantity)
                put("NetValueSum", line.netValueSum)
                put("CalculatedDueDate", line.calculatedDueDate)
                put("PayloadJson", line.payloadJson)
                put("UpdatedAt", line.updatedAt)
                put("AutoStatus", line.autoStatus)
            }
            // AutoStatus is upload-generated state. Re-upserting an existing
            // line must not reset a completed refill to the default Incomplete.
            val requestedAutoStatus = line.autoStatus
            values.remove("AutoStatus")
            val updated = database.update(
                "PurchaseLines",
                values,
                "PurchaseLineKey = ? AND Branch = ? COLLATE NOCASE",
                arrayOf(line.purchaseLineKey, branch)
            )
            if (updated == 0) {
                values.put("AutoStatus", requestedAutoStatus)
                try {
                    database.insertOrThrow("PurchaseLines", null, values)
                } catch (error: SQLiteConstraintException) {
                    // A key owned by another branch must never be overwritten.
                    throw IllegalStateException("Purchase line key already exists outside this branch.", error)
                }
            }
            database.setTransactionSuccessful()
        } finally {
            database.endTransaction()
        }
    }

    /** Manual override wins over the automatically calculated purchase-line status. */
    fun effectivePurchaseLineStatus(purchaseLineKey: String): String? =
        database.rawQuery(
            """SELECT COALESCE(NULLIF(o.ModifiedStatus,''), p.AutoStatus)
               FROM PurchaseLines p
               LEFT JOIN PurchaseLineOverrides o ON o.PurchaseLineKey=p.PurchaseLineKey
               WHERE p.PurchaseLineKey=? AND p.Branch=? COLLATE NOCASE LIMIT 1""",
            arrayOf(purchaseLineKey, branch)
        ).use { cursor -> if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null }

    /** Modified due date takes precedence over the calculated invoice due date. */
    fun effectivePurchaseLineDueDate(purchaseLineKey: String): String? =
        database.rawQuery(
            """SELECT COALESCE(NULLIF(o.ModifiedDueDate,''), NULLIF(p.CalculatedDueDate,''))
               FROM PurchaseLines p
               LEFT JOIN PurchaseLineOverrides o ON o.PurchaseLineKey=p.PurchaseLineKey
               WHERE p.PurchaseLineKey=? AND p.Branch=? COLLATE NOCASE LIMIT 1""",
            arrayOf(purchaseLineKey, branch)
        ).use { cursor -> if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null }

    /** Follow Up manual status is authoritative for the invoice card. */
    fun effectiveFollowUpStatus(invoiceKey: String): String? =
        database.rawQuery(
            """SELECT COALESCE(NULLIF(ModifiedStatus,''), AutoStatus)
               FROM FollowUp WHERE InvoiceKey=? AND Branch=? COLLATE NOCASE LIMIT 1""",
            arrayOf(invoiceKey, branch)
        ).use { cursor -> if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null }

    fun effectiveFollowUpDueDate(invoiceKey: String): String? =
        database.rawQuery(
            """SELECT COALESCE(NULLIF(f.ModifiedDueDate,''),
                 (SELECT MAX(NULLIF(p.CalculatedDueDate,'')) FROM PurchaseLines p
                  WHERE p.InvoiceKey=f.InvoiceKey AND p.Branch=f.Branch COLLATE NOCASE))
               FROM FollowUp f WHERE f.InvoiceKey=? AND f.Branch=? COLLATE NOCASE LIMIT 1""",
            arrayOf(invoiceKey, branch)
        ).use { cursor -> if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null }

    private fun verifyBranchMetadata() {
        val metadataBranch = database.rawQuery(
            "SELECT Branch FROM BranchSnapshotMetadata WHERE Id = 1 LIMIT 1;",
            null
        ).use { cursor ->
            check(cursor.moveToFirst()) { "Branch snapshot metadata is missing." }
            cursor.getString(0)
        }
        check(metadataBranch.equals(branch, ignoreCase = true)) {
            "Local database branch metadata changed; write was rejected."
        }
    }

    /**
     * Closes the only writable connection after checkpointing WAL so a stable
     * immutable file can be packaged. The caller must reopen the branch session
     * after snapshot upload completes.
     */
    fun checkpointAndCloseForSnapshot() {
        check(database.isOpen) { "Branch database session is already closed." }
        check(!database.inTransaction()) { "Cannot snapshot while a database transaction is active." }
        val journalMode = database.rawQuery("PRAGMA journal_mode", null).use { cursor ->
            check(cursor.moveToFirst()) { "SQLite journal mode could not be read." }
            cursor.getString(0)
        }
        if (journalMode.equals("wal", ignoreCase = true)) {
            database.rawQuery("PRAGMA wal_checkpoint(TRUNCATE)", null).use { cursor ->
                check(cursor.moveToFirst() && cursor.getInt(0) == 0) {
                    "SQLite WAL checkpoint is busy; snapshot packaging was aborted."
                }
            }
            database.rawQuery("PRAGMA journal_mode=DELETE", null).use { cursor ->
                check(cursor.moveToFirst() && cursor.getString(0).equals("delete", ignoreCase = true)) {
                    "SQLite could not switch to a stable DELETE journal before snapshot packaging."
                }
            }
        }
        database.close()
        check(!File(databaseFile.absolutePath + "-wal").exists() &&
            !File(databaseFile.absolutePath + "-shm").exists()) {
            "SQLite WAL/SHM sidecars remain after checkpoint; snapshot packaging was aborted."
        }
    }

    override fun close() {
        if (database.isOpen) database.close()
    }
}

data class PurchaseLineRecord(
    val purchaseLineKey: String,
    val invoiceKey: String,
    val membershipId: String,
    val fullTrxTime: String,
    val branch: String,
    val itemCode: String,
    val description: String = "",
    val nphiesPayerCode: String = "",
    val quantity: Double,
    val preNetValue: Double = 0.0,
    val receiptNumber: String = "",
    val trxMonth: String = "",
    val trxDate: String,
    val trxTime: String,
    val loyaltyName: String = "",
    val loyaltyPhone: String = "",
    val sourceFile: String = "",
    val isMilk: Boolean = false,
    val averageQuantity: Double = 0.0,
    val netValueSum: Double = 0.0,
    val calculatedDueDate: String = "",
    val payloadJson: String = "{}",
    val updatedAt: String,
    val autoStatus: String = "Incomplete"
)
