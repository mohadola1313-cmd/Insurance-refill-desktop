package com.insurancerefill.android.data

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import java.io.File
import java.time.Instant

/**
 * Desktop 2.0.8 reference workflow:
 * - Master is compared first, then replaced only after explicit confirmation.
 * - Milk is compared first and can either replace or merge with the saved list.
 * All commits are branch-checked and transactional.
 */
class AndroidReferenceManager(
    private val session: BranchDatabaseSession,
    private val reader: XlsxWorkbookReader = XlsxWorkbookReader()
) {
    fun previewMasterWorkbook(file: File): ReferencePreviewResult =
        preview(file, "MasterCodes", preserveExisting = false)

    fun replaceMasterWorkbook(file: File, expectedPreview: ReferencePreviewResult): ReferenceImportResult {
        require(!expectedPreview.preserveExisting) { "Invalid Master preview mode." }
        return commit(file, "MasterCodes", "MasterRefreshRuns", expectedPreview, isMaster = true)
    }

    fun previewMilkWorkbook(file: File, preserveExisting: Boolean): ReferencePreviewResult =
        preview(file, "MilkCodes", preserveExisting)

    fun refreshMilkWorkbook(file: File, expectedPreview: ReferencePreviewResult): ReferenceImportResult =
        commit(file, "MilkCodes", "MilkRefreshRuns", expectedPreview, isMaster = false)

    private fun preview(
        file: File,
        table: String,
        preserveExisting: Boolean
    ): ReferencePreviewResult {
        require(table == "MasterCodes" || table == "MilkCodes")
        val incoming = readIncomingCodes(file)
        val current = readCurrentCodes(session.database, table).keys
        val incomingSet = incoming.toSet()
        val added = incoming.filterNot(current::contains)
        val removed = if (preserveExisting) emptyList() else current.filterNot(incomingSet::contains).sorted()
        val unchanged = incoming.count(current::contains)
        return ReferencePreviewResult(
            currentCount = current.size,
            incomingCount = incoming.size,
            addedCodes = added,
            removedCodes = removed,
            unchangedCount = unchanged,
            incomingCodes = incoming,
            currentCodes = current,
            table = table,
            preserveExisting = preserveExisting,
            sourceFile = file.name
        )
    }

    private fun commit(
        file: File,
        table: String,
        logTable: String,
        expectedPreview: ReferencePreviewResult,
        isMaster: Boolean
    ): ReferenceImportResult {
        require(table == "MasterCodes" || table == "MilkCodes")
        require(logTable == "MasterRefreshRuns" || logTable == "MilkRefreshRuns")
        check(expectedPreview.table == table) { "Reference preview belongs to a different list." }
        check(expectedPreview.preserveExisting == !isMaster || isMaster) { "Invalid reference preview mode." }
        val incoming = readIncomingCodes(file)
        check(incoming.toSet() == expectedPreview.incomingCodes.toSet()) {
            "تغير محتوى ملف المرجع بعد المعاينة؛ أعد المقارنة قبل الحفظ."
        }
        check(file.name == expectedPreview.sourceFile) {
            "تم اختيار ملف مختلف عن الملف الذي تمت معاينته."
        }

        val db = session.database
        val now = Instant.now().toString()
        var addedCount = 0
        var removedCount = 0
        var retainedCount = 0
        var totalCount = 0
        db.beginTransaction()
        try {
            verifyBranch(db)
            val current = readCurrentCodes(db, table)
            check(current.keys == expectedPreview.currentCodes) {
                "تغيرت قائمة $table منذ المعاينة؛ أعد المقارنة قبل الحفظ."
            }

            val incomingMap = incoming.associateWith<String, String?> { null }
            val finalCodes: Map<String, String?> = when {
                isMaster -> incomingMap
                expectedPreview.preserveExisting -> current.toMutableMap().apply { putAll(incomingMap) }
                else -> incomingMap
            }
            addedCount = incoming.count { it !in current }
            retainedCount = incoming.count { it in current }
            removedCount = if (expectedPreview.preserveExisting) 0 else current.keys.count { it !in incomingMap }
            db.delete(table, null, null)
            finalCodes.toSortedMap().forEach { (code, description) ->
                val values = ContentValues().apply {
                    put("Code", code)
                    if (description == null) putNull("Description") else put("Description", description)
                    put("UpdatedAt", now)
                }
                db.insertOrThrow(table, null, values)
            }
            totalCount = finalCodes.size

            val log = ContentValues().apply {
                put("RefreshedAt", now)
                put("SourceFile", file.name)
                if (isMaster) {
                    put("AddedCount", addedCount)
                    put("RemovedCount", removedCount)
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
        return ReferenceImportResult(
            totalCodes = totalCount,
            addedCodes = addedCount,
            retainedCodes = retainedCount,
            sourceFile = file.name,
            removedCodes = removedCount
        )
    }

    private fun readIncomingCodes(file: File): List<String> =
        reader.readReferenceCodes(file)
            .map(CodeNormalizer::normalize)
            .filter(String::isNotBlank)
            .distinct()
            .sorted()

    private fun readCurrentCodes(db: SQLiteDatabase, table: String): LinkedHashMap<String, String?> {
        require(table == "MasterCodes" || table == "MilkCodes")
        return db.rawQuery("SELECT Code,Description FROM $table ORDER BY Code", null).use { cursor ->
            linkedMapOf<String, String?>().apply {
                while (cursor.moveToNext()) {
                    val code = CodeNormalizer.normalize(cursor.getString(0))
                    if (code.isNotBlank()) put(code, if (cursor.isNull(1)) null else cursor.getString(1))
                }
            }
        }
    }

    private fun verifyBranch(db: SQLiteDatabase) {
        val branch = db.rawQuery("SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1", null).use {
            check(it.moveToFirst()) { "Branch snapshot metadata is missing." }
            it.getString(0)
        }
        check(branch.equals(session.branch, true)) { "Reference update rejected: branch mismatch." }
    }
}
