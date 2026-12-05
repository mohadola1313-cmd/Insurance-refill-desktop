package com.insurancerefill.android.data

import android.content.ContentValues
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
        val incoming = reader.readReferenceCodes(file).map(CodeNormalizer::normalize).filter(String::isNotBlank).distinct()
        check(incoming.isNotEmpty()) { "Reference workbook contains no usable product codes." }
        val db = session.database
        val existing = db.rawQuery("SELECT Code FROM $table", null).use { cursor ->
            buildSet { while (cursor.moveToNext()) add(CodeNormalizer.normalize(cursor.getString(0))) }
        }
        val added = incoming.filterNot(existing::contains)
        val now = Instant.now().toString()
        db.beginTransaction()
        try {
            val branch = db.rawQuery("SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1", null).use {
                check(it.moveToFirst()) { "Branch snapshot metadata is missing." }
                it.getString(0)
            }
            check(branch.equals(session.branch, true)) { "Reference update rejected: branch mismatch." }
            incoming.forEach { code ->
                val values = ContentValues().apply {
                    put("Code", code)
                    putNull("Description")
                    put("UpdatedAt", now)
                }
                db.insertWithOnConflict(table, null, values, android.database.sqlite.SQLiteDatabase.CONFLICT_IGNORE)
            }
            val total = db.rawQuery("SELECT COUNT(*) FROM $table", null).use { it.moveToFirst(); it.getInt(0) }
            val log = ContentValues().apply {
                put(if (isMaster) "RefreshedAt" else "RefreshedAt", now)
                put("SourceFile", file.name)
                if (isMaster) {
                    put("AddedCount", added.size)
                    put("RemovedCount", 0)
                    put("TotalCodes", total)
                } else {
                    put("TotalCodes", total)
                }
            }
            db.insertOrThrow(logTable, null, log)
            db.setTransactionSuccessful()
            return ReferenceImportResult(total, added.size, existing.size, file.name)
        } finally {
            db.endTransaction()
        }
    }
}
