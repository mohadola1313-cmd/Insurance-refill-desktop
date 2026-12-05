package com.insurancerefill.android.data

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import java.io.File
import java.time.Instant

/**
 * Incremental reference-file refresh. Existing reference codes are retained;
 * a newly uploaded workbook only adds previously unseen normalized codes.
 */
class AndroidReferenceManager(
    private val session: BranchDatabaseSession,
    private val reader: XlsxWorkbookReader = XlsxWorkbookReader()
) {
    fun mergeMasterWorkbook(file: File): ReferenceImportResult =
        mergeCodes(file, "MasterCodes", "MasterRefreshRuns", isMaster = true)

    fun mergeMilkWorkbook(file: File): ReferenceImportResult =
        mergeCodes(file, "MilkCodes", "MilkRefreshRuns", isMaster = false)

    private fun mergeCodes(file: File, table: String, logTable: String, isMaster: Boolean): ReferenceImportResult {
        require(table == "MasterCodes" || table == "MilkCodes")
        require(logTable == "MasterRefreshRuns" || logTable == "MilkRefreshRuns")
        val incoming = reader.readReferenceCodes(file)
            .map(CodeNormalizer::normalize)
            .filter(String::isNotBlank)
            .distinct()
        check(incoming.isNotEmpty()) { "Reference workbook contains no usable product codes." }

        val db = session.database
        val now = Instant.now().toString()
        var addedCount = 0
        var existingCount = 0
        var totalCount = 0
        db.beginTransaction()
        try {
            verifyBranch(db)
            // Canonicalize older lowercase/space-padded values first. Keep the
            // description of the surviving row and avoid duplicate logical codes.
            canonicalizeExistingCodes(db, table)
            val existing = readCodes(db, table)
            existingCount = existing.size
            val added = incoming.filterNot(existing::contains)
            addedCount = added.size

            added.forEach { code ->
                val values = ContentValues().apply {
                    put("Code", code)
                    putNull("Description")
                    put("UpdatedAt", now)
                }
                db.insertOrThrow(table, null, values)
            }
            totalCount = db.rawQuery("SELECT COUNT(*) FROM $table", null).use {
                check(it.moveToFirst())
                it.getInt(0)
            }
            val log = ContentValues().apply {
                put("RefreshedAt", now)
                put("SourceFile", file.name)
                if (isMaster) {
                    put("AddedCount", addedCount)
                    put("RemovedCount", 0)
                    put("TotalCodes", totalCount)
                } else {
                    put("TotalCodes", totalCount)
                }
            }
            db.insertOrThrow(logTable, null, log)
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
        return ReferenceImportResult(totalCount, addedCount, existingCount, file.name)
    }

    private fun verifyBranch(db: SQLiteDatabase) {
        val branch = db.rawQuery("SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1", null).use {
            check(it.moveToFirst()) { "Branch snapshot metadata is missing." }
            it.getString(0)
        }
        check(branch.equals(session.branch, true)) { "Reference update rejected: branch mismatch." }
    }

    private fun readCodes(db: SQLiteDatabase, table: String): Set<String> =
        db.rawQuery("SELECT Code FROM $table", null).use { cursor ->
            buildSet { while (cursor.moveToNext()) add(CodeNormalizer.normalize(cursor.getString(0))) }
        }

    private fun canonicalizeExistingCodes(db: SQLiteDatabase, table: String) {
        val original = db.rawQuery("SELECT Code FROM $table ORDER BY Code", null).use { cursor ->
            buildList { while (cursor.moveToNext()) add(cursor.getString(0)) }
        }
        original.forEach { oldCode ->
            val normalized = CodeNormalizer.normalize(oldCode)
            if (normalized.isBlank()) {
                db.delete(table, "Code=?", arrayOf(oldCode))
            } else if (normalized != oldCode) {
                val collision = db.rawQuery(
                    "SELECT 1 FROM $table WHERE Code=? LIMIT 1",
                    arrayOf(normalized)
                ).use { it.moveToFirst() }
                if (collision) {
                    db.delete(table, "Code=?", arrayOf(oldCode))
                } else {
                    val values = ContentValues().apply { put("Code", normalized) }
                    check(db.update(table, values, "Code=?", arrayOf(oldCode)) == 1) {
                        "تعذر توحيد كود مرجعي قديم."
                    }
                }
            }
        }
    }
}
