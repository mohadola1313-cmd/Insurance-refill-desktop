package com.insurancerefill.android.data

import java.time.LocalDate
import java.time.LocalDateTime
import java.time.LocalTime
import java.time.format.DateTimeFormatter
import java.time.format.DateTimeParseException
import java.math.BigDecimal
import java.math.RoundingMode
import java.util.Locale

data class IncomingSaleRow(
    val receiptNumber: String = "",
    val branch: String,
    val trxMonth: String = "",
    val trxDate: String,
    val trxTime: String,
    val loyaltyName: String = "",
    val loyaltyPhone: String = "",
    val itemCode: String,
    val description: String = "",
    val quantity: BigDecimal,
    val preNetValue: BigDecimal = BigDecimal.ZERO,
    val membershipId: String,
    val sourceFile: String,
    val nphiesPayerCode: String = ""
)

data class RejectedImportRow(val itemCode: String, val description: String, val rowCount: Int, val reason: String)
data class ImportPreview(
    val sourceRows: Int,
    val acceptedRows: Int,
    val rejectedRows: Int,
    val milkRowsOmitted: Int,
    val rejectedCodes: List<RejectedImportRow>,
    val masterCodes: Set<String> = emptySet(),
    val milkCodes: Set<String> = emptySet(),
    val keepMilk: Boolean = false
)
data class ImportResult(
    val sourceRows: Int,
    val acceptedRows: Int,
    val insertedRows: Int,
    val updatedRows: Int,
    val duplicateRowsMerged: Int,
    val rejectedRows: Int,
    val milkRowsOmitted: Int,
    val rejectedCodes: List<RejectedImportRow>,
    val importedAt: String
)
data class WorkbookReadResult(
    val rows: List<IncomingSaleRow>,
    val worksheetName: String,
    val dataRowCount: Int,
    val warnings: List<String>
)
data class ReferencePreviewResult(
    val currentCount: Int,
    val incomingCount: Int,
    val addedCodes: List<String>,
    val removedCodes: List<String>,
    val unchangedCount: Int,
    val incomingCodes: List<String>,
    val currentCodes: Set<String>,
    val table: String,
    val preserveExisting: Boolean,
    val sourceFile: String
)
data class ReferenceImportResult(
    val totalCodes: Int,
    val addedCodes: Int,
    val retainedCodes: Int,
    val sourceFile: String,
    val removedCodes: Int = 0
)

object CodeNormalizer {
    fun normalize(value: String?): String =
        value.orEmpty().trim().filterNot(Char::isWhitespace).uppercase()
}

object RefillRules {
    fun purchaseLineKey(membershipId: String, fullTrxTime: String, branch: String, itemCode: String) =
        listOf(membershipId.trim(), fullTrxTime.trim(), branch.trim().uppercase(), itemCode.trim().uppercase()).joinToString("|")

    fun invoiceKey(membershipId: String, fullTrxTime: String, branch: String) =
        listOf(membershipId.trim(), fullTrxTime.trim(), branch.trim().uppercase()).joinToString("|")

    fun fullTrxTime(date: String, time: String): String {
        val d = parseDate(date)
        val t = parseTime(time)
        return LocalDateTime.of(d, t).format(DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss", Locale.ROOT))
    }

    fun dueDate(transactionDate: LocalDate, hasMilk: Boolean, milkInvoiceQuantity: BigDecimal, nonMilkAverage: BigDecimal): LocalDate {
        if (hasMilk) {
            val days = if (milkInvoiceQuantity >= BigDecimal.TEN) 28
            else milkInvoiceQuantity.multiply(BigDecimal("2.8")).setScale(0, RoundingMode.HALF_UP).toInt().coerceAtLeast(0)
            return transactionDate.plusDays(days.toLong())
        }
        val days = when {
            nonMilkAverage <= BigDecimal("1.5") -> 28
            nonMilkAverage <= BigDecimal("2.5") -> 56
            else -> 84
        }
        return transactionDate.plusDays(days.toLong())
    }

    fun parseDate(value: String): LocalDate {
        val raw = value.trim()
        val patterns = listOf("yyyy-MM-dd", "M/d/yyyy", "MM/dd/yyyy", "d/M/yyyy", "dd/MM/yyyy", "dd-MM-yyyy")
        for (pattern in patterns) try { return LocalDate.parse(raw, DateTimeFormatter.ofPattern(pattern, Locale.US)) } catch (_: DateTimeParseException) {}
        return LocalDate.parse(raw)
    }

    fun parseTime(value: String): LocalTime {
        val raw = value.trim()
        val patterns = listOf("H:mm:ss", "HH:mm:ss", "H:mm", "HH:mm", "h:mm:ss a", "h:mm a")
        for (pattern in patterns) try { return LocalTime.parse(raw, DateTimeFormatter.ofPattern(pattern, Locale.US)) } catch (_: DateTimeParseException) {}
        return LocalTime.parse(raw)
    }
}
