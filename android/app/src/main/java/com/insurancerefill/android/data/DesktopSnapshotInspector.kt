package com.insurancerefill.android.data

import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteException
import java.io.File

enum class SnapshotCompatibility {
    COMPATIBLE_READ_ONLY,
    INCOMPATIBLE,
    INVALID_OR_UNSAFE
}

data class SnapshotInspectionResult(
    val compatibility: SnapshotCompatibility,
    val message: String,
    val sqliteUserVersion: Int? = null,
    val snapshotFormatVersion: String? = null,
    val tablesFound: Set<String> = emptySet(),
    val warnings: List<String> = emptyList()
) {
    val canRead: Boolean get() = compatibility == SnapshotCompatibility.COMPATIBLE_READ_ONLY
    // This phase deliberately provides no write/migration permission.
    val canWrite: Boolean get() = false
}

/**
 * Opens a supplied SQLite snapshot read-only and validates its structure,
 * integrity and branch isolation. It never mutates the source database.
 */
class DesktopSnapshotInspector {
    fun inspect(databaseFile: File, expectedBranch: String): SnapshotInspectionResult {
        val branch = expectedBranch.trim()
        if (branch.isEmpty()) return invalid("Expected branch is required.")
        if (!databaseFile.isFile || databaseFile.length() <= 0L) {
            return invalid("Snapshot file is missing or empty.")
        }

        var db: SQLiteDatabase? = null
        return try {
            db = SQLiteDatabase.openDatabase(
                databaseFile.absolutePath,
                null,
                SQLiteDatabase.OPEN_READONLY or SQLiteDatabase.NO_LOCALIZED_COLLATORS
            )

            val integrity = scalar(db, "PRAGMA integrity_check;")
            if (!integrity.equals("ok", ignoreCase = true)) {
                return invalid("SQLite integrity_check failed: $integrity")
            }

            val userVersion = scalar(db, "PRAGMA user_version;")?.toIntOrNull()
                ?: return invalid("SQLite user_version could not be read.")

            val tables = querySet(
                db,
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';"
            )
            val missingTables = PortableSchemaContract.requiredTables
                .map { it.name }
                .filterNot { required -> tables.any { it.equals(required, ignoreCase = true) } }
            if (missingTables.isNotEmpty()) {
                return incompatible("Required tables are missing: ${missingTables.joinToString()}", userVersion, tables)
            }

            val missingColumns = mutableListOf<String>()
            for (contract in PortableSchemaContract.requiredTables) {
                val actual = tableColumns(db, contract.name)
                contract.requiredColumns.filterNot { required ->
                    actual.any { it.equals(required, ignoreCase = true) }
                }.forEach { missingColumns += "${contract.name}.$it" }
            }
            if (missingColumns.isNotEmpty()) {
                return incompatible("Required columns are missing: ${missingColumns.joinToString()}", userVersion, tables)
            }

            val format = scalar(
                db,
                "SELECT FormatVersion FROM BranchSnapshotMetadata WHERE Id=1 LIMIT 1;"
            ) ?: return invalid("Branch snapshot metadata is missing.")
            if (format != PortableSchemaContract.SNAPSHOT_FORMAT_VERSION) {
                return incompatible("Unsupported snapshot format version: $format", userVersion, tables, format)
            }

            val metadataBranch = scalar(db, "SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1 LIMIT 1;")
            if (!metadataBranch.equals(branch, ignoreCase = true)) {
                return invalid("Snapshot branch does not match the requested branch.")
            }

            // Desktop 2.0.7 snapshots are user_version=0. Android has not
            // introduced a writable schema or reviewed migrations yet, so no
            // non-zero user_version is accepted as a compatible snapshot.
            if (userVersion != PortableSchemaContract.LEGACY_SQLITE_USER_VERSION) {
                return incompatible("Unsupported SQLite user_version: $userVersion", userVersion, tables, format)
            }

            val foreignKeyViolations = countRows(db, "PRAGMA foreign_key_check;")
            if (foreignKeyViolations != 0L) {
                return invalid("SQLite foreign-key check failed with $foreignKeyViolations violation(s).")
            }

            val isolationErrors = validateBranchIsolation(db, branch)
            if (isolationErrors.isNotEmpty()) {
                return invalid(isolationErrors.joinToString(" "))
            }

            val warnings = buildList {
                if (userVersion == PortableSchemaContract.LEGACY_SQLITE_USER_VERSION) {
                    add("Desktop 2.0.7 legacy database has user_version=0; compatibility was established by structural validation.")
                }
                add("Snapshot is read-only. No schema migration or live-data write is permitted in this build.")
                if (!tables.any { it.equals("MedicalDocuments", true) }) {
                    add("MedicalDocuments table is absent from this snapshot; medical-document sync remains disabled.")
                }
            }
            SnapshotInspectionResult(
                SnapshotCompatibility.COMPATIBLE_READ_ONLY,
                "Snapshot structure, integrity and branch isolation checks passed.",
                userVersion,
                format,
                tables,
                warnings
            )
        } catch (e: SQLiteException) {
            invalid("SQLite snapshot could not be safely inspected: ${e.message ?: "unknown SQLite error"}")
        } catch (e: SecurityException) {
            invalid("Snapshot access was denied.")
        } finally {
            db?.close()
        }
    }

    private fun validateBranchIsolation(db: SQLiteDatabase, branch: String): List<String> {
        val errors = mutableListOf<String>()
        val branchTables = listOf("PurchaseLines", "FollowUp", "LegacyFollowUpRows", "SavedPrescriptions")
        for (table in branchTables) {
            val count = scalar(
                db,
                "SELECT COUNT(*) FROM ${quoteIdentifier(table)} WHERE Branch <> ? COLLATE NOCASE;",
                arrayOf(branch)
            )?.toLongOrNull() ?: return listOf("Could not validate branch isolation for $table.")
            if (count != 0L) errors += "$table contains $count rows belonging to another branch."
        }

        // These metadata tables can carry branch identifiers and Drive account metadata.
        // They are not required for reading purchase data, but must not leak other branches.
        for (table in listOf("BranchDriveBackupState", "BranchCloudSnapshotState")) {
            if (tableExists(db, table)) {
                val columns = tableColumns(db, table)
                if (columns.none { it.equals("Branch", true) }) {
                    errors += "$table has no Branch column; branch isolation cannot be proven."
                } else {
                    val otherBranches = scalar(
                        db,
                        "SELECT COUNT(*) FROM ${quoteIdentifier(table)} WHERE Branch <> ? COLLATE NOCASE;",
                        arrayOf(branch)
                    )?.toLongOrNull()
                    if (otherBranches == null || otherBranches != 0L) {
                        errors += "$table contains rows outside the requested branch or could not be checked."
                    }
                }
            }
        }

        val users = scalar(db, "SELECT COUNT(*) FROM Users;")?.toLongOrNull()
            ?: return listOf("Could not validate user isolation.")
        if (users != 0L) errors += "Branch snapshot contains $users user records."

        val orphanOverrides = scalar(
            db,
            """SELECT COUNT(*) FROM PurchaseLineOverrides o
               LEFT JOIN PurchaseLines p ON p.PurchaseLineKey=o.PurchaseLineKey
               WHERE p.PurchaseLineKey IS NULL;"""
        )?.toLongOrNull() ?: return listOf("Could not validate purchase-line override ownership.")
        if (orphanOverrides != 0L) errors += "Snapshot contains $orphanOverrides orphan purchase-line overrides."

        val prescriptionOrphans = scalar(
            db,
            """SELECT COUNT(*) FROM SavedPrescriptionLines l
               LEFT JOIN SavedPrescriptions p ON p.Id=l.PrescriptionId
               WHERE p.Id IS NULL;"""
        )?.toLongOrNull() ?: return listOf("Could not validate saved prescription ownership.")
        if (prescriptionOrphans != 0L) errors += "Snapshot contains $prescriptionOrphans orphan saved-prescription lines."

        val hasMedical = tableExists(db, "MedicalDocuments")
        val hasQueue = tableExists(db, "MedicalDocumentSyncQueue")
        if (hasMedical != hasQueue) {
            errors += "Medical document tables are incomplete; both MedicalDocuments and MedicalDocumentSyncQueue must exist together."
        }
        if (hasMedical && hasQueue) {
            val medicalColumns = tableColumns(db, "MedicalDocuments")
            val queueColumns = tableColumns(db, "MedicalDocumentSyncQueue")
            val requiredMedicalColumns = setOf(
                "DocumentID", "Branch", "MembershipID", "DocumentType", "OriginalFileName",
                "LocalFilePath", "DriveFileID", "MimeType", "FileSize", "SHA256",
                "UploadedAt", "UploadedBy", "Notes", "SyncStatus", "IsDeleted"
            )
            val requiredQueueColumns = setOf(
                "QueueID", "DocumentID", "Operation", "AttemptCount",
                "NextRetryAt", "LastError", "Status", "CreatedAt"
            )
            val missingMedical = requiredMedicalColumns.filterNot { required ->
                medicalColumns.any { it.equals(required, true) }
            }
            val missingQueue = requiredQueueColumns.filterNot { required ->
                queueColumns.any { it.equals(required, true) }
            }
            if (missingMedical.isNotEmpty() || missingQueue.isNotEmpty()) {
                errors += "Medical document schema is incomplete. Missing MedicalDocuments columns: ${missingMedical.joinToString()}; missing MedicalDocumentSyncQueue columns: ${missingQueue.joinToString()}."
            } else {
                val medicalOther = scalar(
                    db,
                    "SELECT COUNT(*) FROM MedicalDocuments WHERE Branch <> ? COLLATE NOCASE;",
                    arrayOf(branch)
                )?.toLongOrNull()
                if (medicalOther == null || medicalOther != 0L) {
                    errors += "MedicalDocuments contains rows outside the requested branch or could not be checked."
                }
                val queueOutsideBranch = scalar(
                    db,
                    """SELECT COUNT(*) FROM MedicalDocumentSyncQueue q
                       WHERE NOT EXISTS (
                           SELECT 1 FROM MedicalDocuments d
                           WHERE d.DocumentID=q.DocumentID AND d.Branch=? COLLATE NOCASE
                       );""",
                    arrayOf(branch)
                )?.toLongOrNull()
                if (queueOutsideBranch == null || queueOutsideBranch != 0L) {
                    errors += "MedicalDocumentSyncQueue contains records outside the requested branch or orphan records."
                }
            }
        }
        return errors
    }

    private fun tableExists(db: SQLiteDatabase, table: String): Boolean =
        scalar(
            db,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=? COLLATE NOCASE;",
            arrayOf(table)
        )?.toLongOrNull()?.let { it > 0L } ?: false

    private fun tableColumns(db: SQLiteDatabase, table: String): Set<String> {
        val result = linkedSetOf<String>()
        db.rawQuery("PRAGMA table_info(${quoteIdentifier(table)});", null).use { cursor ->
            val nameIndex = cursor.getColumnIndex("name")
            while (cursor.moveToNext()) result += cursor.getString(nameIndex)
        }
        return result
    }

    private fun querySet(db: SQLiteDatabase, sql: String): Set<String> {
        val result = linkedSetOf<String>()
        db.rawQuery(sql, null).use { cursor -> while (cursor.moveToNext()) result += cursor.getString(0) }
        return result
    }

    private fun countRows(db: SQLiteDatabase, sql: String): Long =
        db.rawQuery(sql, null).use { cursor ->
            var count = 0L
            while (cursor.moveToNext()) count++
            count
        }

    private fun scalar(db: SQLiteDatabase, sql: String, args: Array<String>? = null): String? =
        db.rawQuery(sql, args).use { cursor ->
            if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null
        }

    private fun quoteIdentifier(value: String): String =
        "\"" + value.replace("\"", "\"\"") + "\""

    private fun invalid(message: String) = SnapshotInspectionResult(
        SnapshotCompatibility.INVALID_OR_UNSAFE, message
    )

    private fun incompatible(
        message: String,
        userVersion: Int,
        tables: Set<String>,
        format: String? = null
    ) = SnapshotInspectionResult(
        SnapshotCompatibility.INCOMPATIBLE, message, userVersion, format, tables
    )
}
