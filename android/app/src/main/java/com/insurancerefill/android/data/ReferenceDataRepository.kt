package com.insurancerefill.android.data

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import java.io.File
import java.time.Instant

data class ReferenceCodeDiff(
    val incomingCount: Int,
    val addedCodes: List<String>,
    val removedCodes: List<String>,
    val unchangedCount: Int
)

class ReferenceDataRepository(
    private val session: BranchDatabaseSession,
    private val reader: XlsxWorkbookReader = XlsxWorkbookReader()
) {
    fun previewMaster(file: File): ReferenceCodeDiff =
        diff(readCurrent("MasterCodes"), reader.readReferenceCodes(file))

    fun refreshMaster(file: File): ReferenceImportResult {
        val incoming = reader.readReferenceCodes(file)
        val current = readCurrent("MasterCodes")
        val comparison = diff(current, incoming)
        val now = Instant.now().toString()
        val db = session.database
        db.beginTransaction()
        try {
            verifyBranch()
            replaceCodes(db, "MasterCodes", incoming, now)
            val log = ContentValues().apply {
                put("RefreshedAt", now)
                put("SourceFile", file.name)
                put("AddedCount", comparison.addedCodes.size)
                put("RemovedCount", comparison.removedCodes.size)
                put("TotalCodes", incoming.size)
            }
            db.insertOrThrow("MasterRefreshRuns", null, log)
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
        return ReferenceImportResult(
            totalCodes = incoming.size,
            addedCodes = comparison.addedCodes.size,
            retainedCodes = comparison.unchangedCount,
            sourceFile = file.name
        )
    }

    fun previewMilk(file: File): ReferenceCodeDiff =
        diff(readCurrent("MilkCodes"), reader.readReferenceCodes(file))

    /**
     * When preserveExisting is true, uploaded codes are merged into the old Milk
     * list; otherwise the uploaded list replaces it, matching Desktop semantics.
     */
    fun refreshMilk(file: File, preserveExisting: Boolean = false): ReferenceImportResult {
        val incoming = reader.readReferenceCodes(file)
        val current = readCurrent("MilkCodes")
        val comparison = diff(current, incoming)
        val finalCodes = if (preserveExisting) (current + incoming).distinct() else incoming
        val now = Instant.now().toString()
        val db = session.database
        db.beginTransaction()
        try {
            verifyBranch()
            replaceCodes(db, "MilkCodes", finalCodes, now)
            val log = ContentValues().apply {
                put("RefreshedAt", now)
                put("SourceFile", file.name)
                put("TotalCodes", finalCodes.size)
            }
            db.insertOrThrow("MilkRefreshRuns", null, log)
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
        return ReferenceImportResult(
            totalCodes = finalCodes.size,
            addedCodes = comparison.addedCodes.size,
            retainedCodes = comparison.unchangedCount,
            sourceFile = file.name
        )
    }

    fun masterCount(): Int = count("MasterCodes")
    fun milkCount(): Int = count("MilkCodes")

    private fun readCurrent(table: String): List<String> {
        require(table == "MasterCodes" || table == "MilkCodes")
        return session.database.rawQuery("SELECT Code FROM $table ORDER BY Code", null).use { cursor ->
            buildList { while (cursor.moveToNext()) add(CodeNormalizer.normalize(cursor.getString(0))) }
                .filter(String::isNotBlank)
                .distinct()
        }
    }

    private fun count(table: String): Int {
        require(table == "MasterCodes" || table == "MilkCodes")
        return session.database.rawQuery("SELECT COUNT(*) FROM $table", null).use {
            check(it.moveToFirst())
            it.getInt(0)
        }
    }

    private fun diff(current: List<String>, incoming: List<String>): ReferenceCodeDiff {
        require(incoming.isNotEmpty()) { "ملف الأكواد فارغ؛ لم يتم تغيير القائمة الحالية." }
        val old = current.map(CodeNormalizer::normalize).toSet()
        val next = incoming.map(CodeNormalizer::normalize).filter(String::isNotBlank).toSet()
        return ReferenceCodeDiff(
            incomingCount = next.size,
            addedCodes = (next - old).sorted(),
            removedCodes = (old - next).sorted(),
            unchangedCount = (old intersect next).size
        )
    }

    private fun replaceCodes(db: SQLiteDatabase, table: String, codes: List<String>, now: String) {
        require(table == "MasterCodes" || table == "MilkCodes")
        val normalized = codes.map(CodeNormalizer::normalize).filter(String::isNotBlank).distinct()
        require(normalized.isNotEmpty()) { "لا يمكن استبدال قائمة الأكواد بقائمة فارغة." }
        db.delete(table, null, null)
        normalized.forEach { code ->
            val values = ContentValues().apply {
                put("Code", code)
                putNull("Description")
                put("UpdatedAt", now)
            }
            db.insertOrThrow(table, null, values)
        }
    }

    private fun verifyBranch() {
        val metadataBranch = session.database.rawQuery(
            "SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1", null
        ).use {
            check(it.moveToFirst()) { "بيانات الفرع غير موجودة." }
            it.getString(0)
        }
        check(metadataBranch.equals(session.branch, true)) {
            "تم رفض التعديل بسبب اختلاف بيانات الفرع."
        }
    }
}
