package com.insurancerefill.android.data

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import org.json.JSONObject
import java.math.BigDecimal
import java.time.LocalDate
import java.time.format.DateTimeFormatter
import java.time.Instant

class AndroidSalesImportEngine(private val session: BranchDatabaseSession) {
    fun preview(rows: List<IncomingSaleRow>, keepMilk: Boolean): ImportPreview {
        require(rows.isNotEmpty()) { "لا توجد صفوف صالحة للمعاينة." }
        val db = session.database
        val master = readCodes(db, "MasterCodes")
        val milk = readCodes(db, "MilkCodes")
        check(master.isNotEmpty()) { "ملف Master غير محمّل." }
        check(milk.isNotEmpty()) { "قائمة Milk غير محمّلة." }
        val rejected = linkedMapOf<String, MutableList<String>>()
        var accepted = 0
        var omittedMilk = 0
        rows.forEach { row ->
            val code = CodeNormalizer.normalize(row.itemCode)
            val reason = when {
                !row.branch.trim().equals(session.branch, true) -> "العملية تخص فرعًا آخر"
                code.isBlank() -> "كود الصنف فارغ"
                row.membershipId.isBlank() -> "Membership ID مفقود"
                !master.contains(code) && !milk.contains(code) -> "الكود غير موجود في Master أو Milk"
                milk.contains(code) && !keepMilk -> null
                else -> ""
            }
            when {
                reason == null -> omittedMilk++
                reason.isNotEmpty() -> rejected.getOrPut(code.ifBlank { "[EMPTY CODE]" }) { mutableListOf() }.add(reason)
                else -> {
                    try {
                        RefillRules.fullTrxTime(row.trxDate, row.trxTime)
                        accepted++
                    } catch (_: Exception) {
                        rejected.getOrPut("[INVALID DATE/TIME]") { mutableListOf() }.add("تاريخ أو وقت غير صالح")
                    }
                }
            }
        }
        val groups = rejected.map { (code, reasons) ->
            RejectedImportRow(code, "", reasons.size, reasons.first())
        }
        return ImportPreview(rows.size, accepted, groups.sumOf { it.rowCount }, omittedMilk, groups)
    }

    fun import(rows: List<IncomingSaleRow>, keepMilk: Boolean): ImportResult {
        val preview = preview(rows, keepMilk)
        check(preview.acceptedRows > 0) { "لا توجد صفوف مقبولة للاستيراد." }
        val db = session.database
        val accepted = mutableListOf<PreparedLine>()
        val master = readCodes(db, "MasterCodes")
        val milk = readCodes(db, "MilkCodes")
        rows.forEach { row ->
            val code = CodeNormalizer.normalize(row.itemCode)
            if (row.branch.trim().equals(session.branch, true) &&
                row.membershipId.isNotBlank() && code.isNotBlank() &&
                (master.contains(code) || milk.contains(code)) && (keepMilk || !milk.contains(code))
            ) {
                try {
                    val fullTime = RefillRules.fullTrxTime(row.trxDate, row.trxTime)
                    accepted += PreparedLine(
                        RefillRules.purchaseLineKey(row.membershipId, fullTime, session.branch, code),
                        RefillRules.invoiceKey(row.membershipId, fullTime, session.branch),
                        row, fullTime, code, milk.contains(code)
                    )
                } catch (_: Exception) {
                    // Invalid date/time rows were already counted as rejected by preview().
                }
            }
        }
        val merged = accepted.groupBy { it.purchaseLineKey }.map { (_, sameKey) ->
            val first = sameKey.first()
            first.copy(
                row = first.row.copy(
                    quantity = sameKey.fold(BigDecimal.ZERO) { total, item -> total + item.row.quantity },
                    preNetValue = sameKey.fold(BigDecimal.ZERO) { total, item -> total + item.row.preNetValue }
                )
            )
        }
        val latestIncoming = accepted.maxOfOrNull { RefillRules.parseDate(it.row.trxDate) }
        val latestStored = db.rawQuery(
            "SELECT MAX(TrxDate) FROM PurchaseLines WHERE Branch = ? COLLATE NOCASE",
            arrayOf(session.branch)
        ).use { cursor -> if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null }
        if (latestStored != null && latestIncoming != null) {
            check(latestIncoming.isAfter(RefillRules.parseDate(latestStored))) {
                "تم رفض الملف: أحدث تاريخ محفوظ هو $latestStored، وأحدث تاريخ في الملف ليس أحدث منه."
            }
        }

        val now = Instant.now().toString()
        var inserted = 0
        var updated = 0
        db.beginTransaction()
        try {
            verifySessionBranch(db)
            merged.forEach { line ->
                val existing = db.rawQuery(
                    "SELECT 1 FROM PurchaseLines WHERE PurchaseLineKey = ? AND Branch = ? COLLATE NOCASE",
                    arrayOf(line.purchaseLineKey, session.branch)
                ).use { it.moveToFirst() }
                val values = ContentValues().apply {
                    put("PurchaseLineKey", line.purchaseLineKey)
                    put("InvoiceKey", line.invoiceKey)
                    put("MembershipId", line.row.membershipId.trim())
                    put("FullTrxTime", line.fullTrxTime)
                    put("Branch", session.branch)
                    put("ItemCode", line.itemCode)
                    put("Description", line.row.description)
                    put("NphiesPayerCode", line.row.nphiesPayerCode)
                    put("Quantity", line.row.quantity.toDouble())
                    put("PreNetValue", line.row.preNetValue.toDouble())
                    put("ReceiptNumber", line.row.receiptNumber)
                    put("TrxMonth", line.row.trxMonth)
                    put("TrxDate", RefillRules.parseDate(line.row.trxDate).toString())
                    put("TrxTime", line.row.trxTime)
                    put("LoyaltyName", line.row.loyaltyName)
                    put("LoyaltyPhone", line.row.loyaltyPhone)
                    put("SourceFile", line.row.sourceFile)
                    put("IsMilk", if (line.isMilk) 1 else 0)
                    put("PayloadJson", payloadJson(line))
                    put("UpdatedAt", now)
                    put("AutoStatus", "Incomplete")
                }
                if (existing) {
                    val count = db.update(
                        "PurchaseLines", values,
                        "PurchaseLineKey = ? AND Branch = ? COLLATE NOCASE",
                        arrayOf(line.purchaseLineKey, session.branch)
                    )
                    check(count == 1) { "تعذر تحديث سطر الشراء." }
                    updated++
                } else {
                    db.insertOrThrow("PurchaseLines", null, values)
                    inserted++
                }
            }

            val affectedInvoices = merged.map { it.invoiceKey }.distinct()
            affectedInvoices.forEach { recalculateInvoice(db, it, now) }
            updateAutomaticCompletion(db)
            updateFollowUpAutoStatuses(db)

            val log = ContentValues().apply {
                put("StartedAt", now)
                put("SourceFiles", rows.map { it.sourceFile }.distinct().joinToString(" | "))
                put("AcceptedRows", accepted.size)
                put("RejectedRows", preview.rejectedRows)
                put("InsertedRows", inserted)
                put("UpdatedRows", updated)
                put("DuplicateRowsMerged", accepted.size - merged.size)
                put("MilkRowsOmitted", preview.milkRowsOmitted)
            }
            db.insertOrThrow("ImportRuns", null, log)
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
        return ImportResult(
            rows.size, accepted.size, inserted, updated, accepted.size - merged.size,
            preview.rejectedRows, preview.milkRowsOmitted, preview.rejectedCodes, now
        )
    }

    private fun payloadJson(line: PreparedLine): String = JSONObject()
        .put("PurchaseLineKey", line.purchaseLineKey)
        .put("InvoiceKey", line.invoiceKey)
        .put("MembershipId", line.row.membershipId.trim())
        .put("FullTrxTime", line.fullTrxTime)
        .put("Branch", session.branch)
        .put("ItemCode", line.itemCode)
        .put("Description", line.row.description)
        .put("Quantity", line.row.quantity.toDouble())
        .put("PreNetValue", line.row.preNetValue.toDouble())
        .put("ReceiptNumber", line.row.receiptNumber)
        .put("TrxMonth", line.row.trxMonth)
        .put("TrxDate", RefillRules.parseDate(line.row.trxDate).toString())
        .put("TrxTime", line.row.trxTime)
        .put("LoyaltyName", line.row.loyaltyName)
        .put("LoyaltyPhone", line.row.loyaltyPhone)
        .put("SourceFile", line.row.sourceFile)
        .put("IsMilk", line.isMilk)
        .put("AutoStatus", "Incomplete")
        .put("NphiesPayerCode", line.row.nphiesPayerCode)
        .toString()

    private fun recalculateInvoice(db: SQLiteDatabase, invoiceKey: String, now: String) {
        val lines = mutableListOf<InvoiceLine>()
        db.rawQuery(
            "SELECT PurchaseLineKey, TrxDate, Quantity, PreNetValue, IsMilk, LoyaltyPhone FROM PurchaseLines WHERE InvoiceKey = ? AND Branch = ? COLLATE NOCASE",
            arrayOf(invoiceKey, session.branch)
        ).use { cursor ->
            while (cursor.moveToNext()) lines += InvoiceLine(
                cursor.getString(0), cursor.getString(1), BigDecimal.valueOf(cursor.getDouble(2)),
                BigDecimal.valueOf(cursor.getDouble(3)), cursor.getInt(4) != 0,
                if (cursor.isNull(5)) "" else cursor.getString(5)
            )
        }
        if (lines.isEmpty()) return
        val totalQuantity = lines.fold(BigDecimal.ZERO) { sum, line -> sum + line.quantity }
        val average = totalQuantity.divide(BigDecimal(lines.size), 8, java.math.RoundingMode.HALF_UP)
        val totalNet = lines.fold(BigDecimal.ZERO) { sum, line -> sum + line.net }
        val hasMilk = lines.any { it.isMilk }
        val milkQuantity = lines.filter { it.isMilk }.fold(BigDecimal.ZERO) { sum, line -> sum + line.quantity }
        val dueDate = if (lines.all { it.phone.isBlank() }) "" else
            RefillRules.dueDate(RefillRules.parseDate(lines.first().date), hasMilk, milkQuantity, average).format(DateTimeFormatter.ISO_LOCAL_DATE)

        lines.forEach { line ->
            val values = ContentValues().apply {
                put("AverageQuantity", average.toDouble())
                put("NetValueSum", totalNet.toDouble())
                put("CalculatedDueDate", dueDate)
                put("UpdatedAt", now)
            }
            db.update("PurchaseLines", values, "PurchaseLineKey = ? AND Branch = ? COLLATE NOCASE", arrayOf(line.key, session.branch))
        }

        // Update only system-owned identity fields. Existing Action, Notes, ModifiedStatus,
        // ModifiedDueDate, Updated and UpdatedBy are deliberately preserved.
        val existing = db.rawQuery("SELECT 1 FROM FollowUp WHERE FollowUpKey = ?", arrayOf(invoiceKey)).use { it.moveToFirst() }
        val first = db.rawQuery(
            "SELECT Branch, LoyaltyPhone, MembershipId, TrxDate, TrxTime, LoyaltyName FROM PurchaseLines WHERE InvoiceKey = ? AND Branch = ? COLLATE NOCASE ORDER BY CASE WHEN LoyaltyPhone <> '' THEN 0 ELSE 1 END LIMIT 1",
            arrayOf(invoiceKey, session.branch)
        ).use { cursor ->
            check(cursor.moveToFirst())
            arrayOf(cursor.getString(0), cursor.getString(1), cursor.getString(2), cursor.getString(3), cursor.getString(4), cursor.getString(5))
        }
        val values = ContentValues().apply {
            put("FollowUpKey", invoiceKey)
            put("InvoiceKey", invoiceKey)
            put("Branch", first[0])
            put("LoyaltyPhone", first[1])
            put("MembershipId", first[2])
            put("TrxDate", first[3])
            put("TrxTime", first[4])
            put("LoyaltyName", first[5])
            put("AutoStatus", "Incomplete")
        }
        if (existing) db.update("FollowUp", values, "FollowUpKey = ?", arrayOf(invoiceKey))
        else db.insertOrThrow("FollowUp", null, values)
    }

    private fun updateAutomaticCompletion(db: SQLiteDatabase) {
        db.execSQL(
            """UPDATE PurchaseLines AS old SET AutoStatus='Complete'
               WHERE old.Branch = ? COLLATE NOCASE AND EXISTS(
                 SELECT 1 FROM PurchaseLines AS newer
                 WHERE newer.MembershipId=old.MembershipId
                   AND newer.Branch=old.Branch COLLATE NOCASE
                   AND newer.ItemCode=old.ItemCode
                   AND newer.FullTrxTime>old.FullTrxTime
               );""",
            arrayOf(session.branch)
        )
    }

    private fun updateFollowUpAutoStatuses(db: SQLiteDatabase) {
        db.execSQL(
            """UPDATE FollowUp SET AutoStatus=CASE WHEN NOT EXISTS(
                 SELECT 1 FROM PurchaseLines p
                 WHERE p.InvoiceKey=FollowUp.InvoiceKey
                   AND p.Branch=FollowUp.Branch COLLATE NOCASE
                   AND p.AutoStatus!='Complete'
               ) THEN 'Complete' ELSE 'Incomplete' END
               WHERE Branch = ? COLLATE NOCASE
                 AND EXISTS(SELECT 1 FROM PurchaseLines p WHERE p.InvoiceKey=FollowUp.InvoiceKey AND p.Branch=FollowUp.Branch COLLATE NOCASE);""",
            arrayOf(session.branch)
        )
    }

    private fun verifySessionBranch(db: SQLiteDatabase) {
        val branch = db.rawQuery("SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1", null).use {
            check(it.moveToFirst()) { "بيانات الفرع غير موجودة." }
            it.getString(0)
        }
        check(branch.equals(session.branch, true)) { "تم رفض الكتابة بسبب اختلاف الفرع." }
    }

    private fun readCodes(db: SQLiteDatabase, table: String): Set<String> =
        db.rawQuery("SELECT Code FROM $table", null).use { cursor ->
            buildSet { while (cursor.moveToNext()) add(CodeNormalizer.normalize(cursor.getString(0))) }
        }

    private data class PreparedLine(
        val purchaseLineKey: String, val invoiceKey: String, val row: IncomingSaleRow,
        val fullTrxTime: String, val itemCode: String, val isMilk: Boolean
    )
    private data class InvoiceLine(
        val key: String, val date: String, val quantity: BigDecimal, val net: BigDecimal,
        val isMilk: Boolean, val phone: String
    )
}
