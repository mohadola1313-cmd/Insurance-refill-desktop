package com.insurancerefill.android.data

import android.content.ContentValues
import android.database.sqlite.SQLiteDatabase
import org.json.JSONObject
import java.math.BigDecimal
import java.math.RoundingMode
import java.math.MathContext
import java.time.Instant
import java.time.LocalDate
import java.time.format.DateTimeFormatter

class AndroidSalesImportEngine(private val session: BranchDatabaseSession) {
    fun preview(rows: List<IncomingSaleRow>, keepMilk: Boolean): ImportPreview {
        require(rows.isNotEmpty()) { "لا توجد صفوف مبيعات للمعاينة." }
        val (master, milk) = readReferenceSets(session.database)
        require(master.isNotEmpty()) { "ملف Master غير محمّل." }
        require(milk.isNotEmpty()) { "قائمة Milk غير محمّلة." }
        val classified = classify(rows, master, milk, keepMilk)
        return ImportPreview(
            sourceRows = rows.size,
            acceptedRows = classified.accepted.size,
            rejectedRows = classified.rejected.values.sumOf { it.count },
            milkRowsOmitted = classified.milkOmitted,
            rejectedCodes = classified.rejected.map { (code, rejection) ->
                RejectedImportRow(code, rejection.description, rejection.count, rejection.reason)
            },
            masterCodes = master,
            milkCodes = milk,
            keepMilk = keepMilk
        )
    }

    fun import(
        rows: List<IncomingSaleRow>,
        keepMilk: Boolean,
        expectedPreview: ImportPreview? = null
    ): ImportResult {
        require(rows.isNotEmpty()) { "لا توجد صفوف مبيعات للاستيراد." }
        val db = session.database
        val (master, milk) = readReferenceSets(db)
        check(master.isNotEmpty()) { "ملف Master غير محمّل." }
        check(milk.isNotEmpty()) { "قائمة Milk غير محمّلة." }
        val classified = classify(rows, master, milk, keepMilk)
        expectedPreview?.let { expected ->
            check(expected.masterCodes == master && expected.milkCodes == milk && expected.keepMilk == keepMilk) {
                "تغيرت قوائم Master أو Milk أو خيار Milk منذ المعاينة؛ أعد معاينة الملف قبل الاستيراد."
            }
            check(
                expected.sourceRows == rows.size &&
                    expected.acceptedRows == classified.accepted.size &&
                    expected.rejectedRows == classified.rejected.values.sumOf { it.count } &&
                    expected.milkRowsOmitted == classified.milkOmitted
            ) { "لم تعد بيانات الاستيراد مطابقة للمعاينة؛ أعد المعاينة قبل التأكيد." }
        }
        check(classified.accepted.isNotEmpty()) { "لا توجد صفوف مقبولة للاستيراد." }

        // Build the unique purchase-line map in one pass. This avoids the
        // temporary groupBy lists and a second full PreparedLine collection,
        // which materially reduces peak memory on larger branch workbooks.
        val mergedByKey = linkedMapOf<String, PreparedLine>()
        var latestIncoming: LocalDate? = null
        classified.accepted.forEach { row ->
            val code = CodeNormalizer.normalize(row.itemCode)
            val transactionDate = RefillRules.parseDate(row.trxDate)
            val previousLatest = latestIncoming
            if (previousLatest == null || transactionDate.isAfter(previousLatest)) {
                latestIncoming = transactionDate
            }
            val fullTime = RefillRules.fullTrxTime(row.trxDate, row.trxTime)
            val key = RefillRules.purchaseLineKey(row.membershipId, fullTime, session.branch, code)
            val incoming = PreparedLine(
                purchaseLineKey = key,
                invoiceKey = RefillRules.invoiceKey(row.membershipId, fullTime, session.branch),
                row = row,
                fullTrxTime = fullTime,
                itemCode = code,
                isMilk = milk.contains(code)
            )
            val previous = mergedByKey[key]
            mergedByKey[key] = if (previous == null) incoming else previous.copy(
                row = previous.row.copy(
                    quantity = previous.row.quantity + row.quantity,
                    preNetValue = previous.row.preNetValue + row.preNetValue
                )
            )
        }
        val merged = mergedByKey.values.toList()

        val now = Instant.now().toString()
        var inserted = 0
        var updated = 0
        db.beginTransaction()
        try {
            verifySessionBranch(db)
            val currentReferences = readReferenceSets(db)
            check(currentReferences.first == master && currentReferences.second == milk) {
                "تغيرت قوائم Master أو Milk أثناء المعاينة؛ أعد معاينة الملف قبل الاستيراد."
            }
            // Keep upload chronology validation in the same write transaction
            // as the import, preventing a stale check if another writer commits.
            val latestStored = db.rawQuery(
                "SELECT MAX(TrxDate) FROM PurchaseLines WHERE Branch = ? COLLATE NOCASE AND TrxDate <> '';",
                arrayOf(session.branch)
            ).use { cursor ->
                if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null
            }
            val latestIncomingDate = latestIncoming
            if (latestStored != null && latestIncomingDate != null) {
                check(latestIncomingDate.isAfter(RefillRules.parseDate(latestStored))) {
                    "تم رفض الملف: أحدث تاريخ محفوظ هو $latestStored، ويجب أن يحتوي الملف على تاريخ أحدث منه."
                }
            }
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
                    // Desktop upsert intentionally preserves AutoStatus on an existing
                    // purchase line. A re-imported historical line must not reopen a
                    // previously completed refill just because the upload also contains
                    // a newer transaction for another line.
                    values.remove("AutoStatus")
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

            val affectedInvoices = merged.mapTo(linkedSetOf()) { it.invoiceKey }
            affectedInvoices.forEach { recalculateInvoice(db, it, now) }
            affectedInvoices += updateAutomaticCompletion(db, merged)
            updateFollowUpAutoStatuses(db, affectedInvoices)

            val log = ContentValues().apply {
                put("StartedAt", now)
                put("SourceFiles", rows.asSequence().map { it.sourceFile }.distinct().joinToString(" | "))
                put("AcceptedRows", classified.accepted.size)
                put("RejectedRows", classified.rejected.values.sumOf { it.count })
                put("InsertedRows", inserted)
                put("UpdatedRows", updated)
                put("DuplicateRowsMerged", classified.accepted.size - merged.size)
                put("MilkRowsOmitted", classified.milkOmitted)
            }
            db.insertOrThrow("ImportRuns", null, log)
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }

        return ImportResult(
            sourceRows = rows.size,
            acceptedRows = classified.accepted.size,
            insertedRows = inserted,
            updatedRows = updated,
            duplicateRowsMerged = classified.accepted.size - merged.size,
            rejectedRows = classified.rejected.values.sumOf { it.count },
            milkRowsOmitted = classified.milkOmitted,
            rejectedCodes = classified.rejected.map { (code, rejection) ->
                RejectedImportRow(code, rejection.description, rejection.count, rejection.reason)
            },
            importedAt = now
        )
    }

    private fun classify(
        rows: List<IncomingSaleRow>,
        master: Set<String>,
        milk: Set<String>,
        keepMilk: Boolean
    ): ClassifiedRows {
        val accepted = mutableListOf<IncomingSaleRow>()
        val rejected = linkedMapOf<String, Rejection>()
        var milkOmitted = 0

        fun reject(key: String, description: String, reason: String) {
            val previous = rejected[key]
            rejected[key] = if (previous == null) Rejection(description, 1, reason)
            else previous.copy(count = previous.count + 1)
        }

        rows.forEach { row ->
            val code = CodeNormalizer.normalize(row.itemCode)
            when {
                !row.branch.trim().equals(session.branch, true) ->
                    reject("[BRANCH MISMATCH]", "Rows outside assigned branch ${session.branch}", "العملية تخص فرعًا آخر")
                code.isBlank() ->
                    reject("[EMPTY CODE]", "Missing item code", "كود الصنف فارغ")
                !master.contains(code) && !milk.contains(code) ->
                    reject(code, row.description, "الكود غير موجود في Master أو Milk")
                milk.contains(code) && !keepMilk -> milkOmitted++
                row.membershipId.isBlank() || row.branch.isBlank() ||
                    row.trxDate.isBlank() || row.trxTime.isBlank() ->
                    reject("[INVALID IDENTITY]", "Missing transaction identity", "بيانات العضوية أو الفرع أو التاريخ والوقت ناقصة")
                else -> {
                    val validTime = runCatching { RefillRules.fullTrxTime(row.trxDate, row.trxTime) }.isSuccess
                    if (validTime) accepted += row.copy(itemCode = code)
                    else reject("[INVALID IDENTITY]", "Invalid transaction date/time", "التاريخ أو الوقت غير صالح")
                }
            }
        }
        return ClassifiedRows(accepted, rejected, milkOmitted)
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
            """SELECT PurchaseLineKey, TrxDate, Quantity, PreNetValue, IsMilk, LoyaltyPhone
               FROM PurchaseLines WHERE InvoiceKey = ? AND Branch = ? COLLATE NOCASE""",
            arrayOf(invoiceKey, session.branch)
        ).use { cursor ->
            while (cursor.moveToNext()) lines += InvoiceLine(
                cursor.getString(0), cursor.getString(1),
                BigDecimal.valueOf(cursor.getDouble(2)),
                BigDecimal.valueOf(cursor.getDouble(3)),
                cursor.getInt(4) != 0,
                if (cursor.isNull(5)) "" else cursor.getString(5)
            )
        }
        if (lines.isEmpty()) return

        val totalQuantity = lines.fold(BigDecimal.ZERO) { sum, line -> sum + line.quantity }
        val average = totalQuantity.divide(BigDecimal(lines.size), MathContext(28, RoundingMode.HALF_UP))
        val totalNet = lines.fold(BigDecimal.ZERO) { sum, line -> sum + line.net }
        val hasMilk = lines.any { it.isMilk }
        val milkQuantity = lines.filter { it.isMilk }.fold(BigDecimal.ZERO) { sum, line -> sum + line.quantity }
        val dueDate = if (lines.all { it.phone.isBlank() }) "" else {
            RefillRules.dueDate(
                RefillRules.parseDate(lines.first().date),
                hasMilk,
                milkQuantity,
                average
            ).format(DateTimeFormatter.ISO_LOCAL_DATE)
        }

        lines.forEach { line ->
            val values = ContentValues().apply {
                put("AverageQuantity", average.toDouble())
                put("NetValueSum", totalNet.toDouble())
                put("CalculatedDueDate", dueDate)
                put("UpdatedAt", now)
            }
            check(db.update(
                "PurchaseLines", values,
                "PurchaseLineKey = ? AND Branch = ? COLLATE NOCASE",
                arrayOf(line.key, session.branch)
            ) == 1) { "تعذر تحديث ملخص الفاتورة." }
        }

        // Only system-owned identity and AutoStatus are changed. User-owned fields
        // (Action, Notes, ModifiedStatus, ModifiedDueDate, Updated, UpdatedBy) remain intact.
        val first = db.rawQuery(
            """SELECT Branch, LoyaltyPhone, MembershipId, TrxDate, TrxTime, LoyaltyName
               FROM PurchaseLines WHERE InvoiceKey = ? AND Branch = ? COLLATE NOCASE
               ORDER BY CASE WHEN LoyaltyPhone <> '' THEN 0 ELSE 1 END LIMIT 1""",
            arrayOf(invoiceKey, session.branch)
        ).use { cursor ->
            check(cursor.moveToFirst())
            arrayOf(
                cursor.getString(0), cursor.getString(1), cursor.getString(2),
                cursor.getString(3), cursor.getString(4), cursor.getString(5)
            )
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
        val existing = db.rawQuery(
            "SELECT 1 FROM FollowUp WHERE FollowUpKey = ?",
            arrayOf(invoiceKey)
        ).use { it.moveToFirst() }
        if (existing) {
            check(db.update("FollowUp", values, "FollowUpKey = ?", arrayOf(invoiceKey)) == 1) {
                "تعذر تحديث بيانات المتابعة."
            }
        } else {
            db.insertOrThrow("FollowUp", null, values)
        }
    }

    /**
     * Re-evaluate only item identities touched by this upload. A newer sale
     * completes older lines for the same member/branch/item; unrelated lines
     * are not scanned or rewritten during every import.
     */
    private fun updateAutomaticCompletion(
        db: SQLiteDatabase,
        importedLines: List<PreparedLine>
    ): Set<String> {
        val affectedInvoices = linkedSetOf<String>()
        val identities = importedLines.mapTo(linkedSetOf()) {
            it.row.membershipId.trim() to it.itemCode
        }
        identities.forEach { identity ->
            val membershipId = identity.first
            val itemCode = identity.second
            val newestFullTime = db.rawQuery(
                """SELECT MAX(FullTrxTime) FROM PurchaseLines
                   WHERE Branch=? COLLATE NOCASE AND MembershipId=? AND ItemCode=?""",
                arrayOf(session.branch, membershipId, itemCode)
            ).use { cursor ->
                check(cursor.moveToFirst() && !cursor.isNull(0)) { "تعذر تحديد أحدث وقت للصنف." }
                cursor.getString(0)
            }
            db.rawQuery(
                """SELECT DISTINCT InvoiceKey FROM PurchaseLines
                   WHERE Branch=? COLLATE NOCASE AND MembershipId=? AND ItemCode=?
                     AND FullTrxTime<? AND InvoiceKey<>''""",
                arrayOf(session.branch, membershipId, itemCode, newestFullTime)
            ).use { cursor ->
                while (cursor.moveToNext()) affectedInvoices += cursor.getString(0)
            }
            db.execSQL(
                """UPDATE PurchaseLines SET AutoStatus='Complete'
                   WHERE Branch=? COLLATE NOCASE AND MembershipId=? AND ItemCode=?
                     AND FullTrxTime<? AND AutoStatus<>'Complete'""",
                arrayOf(session.branch, membershipId, itemCode, newestFullTime)
            )
        }
        return affectedInvoices
    }

    /** Recompute only invoice cards touched by this import or its auto-completion effects. */
    private fun updateFollowUpAutoStatuses(db: SQLiteDatabase, invoiceKeys: Set<String>) {
        invoiceKeys.forEach { invoiceKey ->
            db.execSQL(
                """UPDATE FollowUp SET AutoStatus=CASE WHEN NOT EXISTS(
                     SELECT 1 FROM PurchaseLines p
                     WHERE p.InvoiceKey=FollowUp.InvoiceKey
                       AND p.Branch=FollowUp.Branch COLLATE NOCASE
                       AND COALESCE(p.AutoStatus,'')!='Complete'
                   ) THEN 'Complete' ELSE 'Incomplete' END
                   WHERE InvoiceKey=? AND Branch=? COLLATE NOCASE
                     AND EXISTS(SELECT 1 FROM PurchaseLines p
                                WHERE p.InvoiceKey=FollowUp.InvoiceKey
                                  AND p.Branch=FollowUp.Branch COLLATE NOCASE)
                     AND COALESCE(AutoStatus,'') <> CASE WHEN NOT EXISTS(
                         SELECT 1 FROM PurchaseLines p
                         WHERE p.InvoiceKey=FollowUp.InvoiceKey
                           AND p.Branch=FollowUp.Branch COLLATE NOCASE
                           AND COALESCE(p.AutoStatus,'')!='Complete'
                     ) THEN 'Complete' ELSE 'Incomplete' END""",
                arrayOf(invoiceKey, session.branch)
            )
        }
    }

    private fun verifySessionBranch(db: SQLiteDatabase) {
        val branch = db.rawQuery("SELECT Branch FROM BranchSnapshotMetadata WHERE Id=1", null).use {
            check(it.moveToFirst()) { "بيانات الفرع غير موجودة." }
            it.getString(0)
        }
        check(branch.equals(session.branch, true)) { "تم رفض الكتابة بسبب اختلاف الفرع." }
    }

    private fun readReferenceSets(db: SQLiteDatabase): Pair<Set<String>, Set<String>> {
        fun read(table: String) = db.rawQuery("SELECT Code FROM $table", null).use { cursor ->
            buildSet { while (cursor.moveToNext()) add(CodeNormalizer.normalize(cursor.getString(0))) }
        }
        return read("MasterCodes") to read("MilkCodes")
    }

    private data class PreparedLine(
        val purchaseLineKey: String,
        val invoiceKey: String,
        val row: IncomingSaleRow,
        val fullTrxTime: String,
        val itemCode: String,
        val isMilk: Boolean
    )
    private data class InvoiceLine(
        val key: String,
        val date: String,
        val quantity: BigDecimal,
        val net: BigDecimal,
        val isMilk: Boolean,
        val phone: String
    )
    private data class Rejection(val description: String, val count: Int, val reason: String)
    private data class ClassifiedRows(
        val accepted: List<IncomingSaleRow>,
        val rejected: Map<String, Rejection>,
        val milkOmitted: Int
    )
}
