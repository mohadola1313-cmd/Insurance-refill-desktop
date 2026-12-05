package com.insurancerefill.android.data

import org.xmlpull.v1.XmlPullParser
import org.xmlpull.v1.XmlPullParserFactory
import java.io.File
import java.net.URI
import java.text.DecimalFormat
import java.time.LocalDate
import java.time.LocalTime
import java.time.format.DateTimeFormatter
import java.util.zip.ZipFile

/**
 * Small, dependency-free XLSX reader for the first worksheet.
 * Reads OOXML shared strings/inline strings and cell values using Android's XML pull parser.
 * Formula cells are read from their cached value; formulas are not recalculated.
 */
class XlsxWorkbookReader {
    fun readSales(file: File): WorkbookReadResult {
        require(file.isFile && file.length() > 0) { "ملف Excel غير موجود أو فارغ." }
        ZipFile(file).use { zip ->
            validateWorkbookArchive(zip, file)
            val shared = readSharedStrings(zip)
            val styles = readZeroMasks(zip)
            val sheetPath = firstSheetPath(zip)
            val rows = readSheet(zip, sheetPath, shared, styles)
            require(rows.isNotEmpty()) { "ورقة العمل فارغة." }
            val header = rows.first()
            val headerMap = header.mapIndexedNotNull { index, value ->
                val key = normalizeHeader(value)
                if (key.isBlank()) null else key to index
            }.toMap()
            val required = listOf(
                "LOCATION", "RECEIPTNUMBER", "TRXMONTH", "TRXDATE", "TRXTIME",
                "MEMBERSHIPID", "LOYALTYNAME", "LOYALTYPHONE", "CODE",
                "DESCRIPTION", "QUANTITY", "PRENETVALUE"
            )
            val missing = required.filterNot(headerMap::containsKey)
            require(missing.isEmpty()) { "أعمدة ملف المبيعات غير مكتملة: ${missing.joinToString()}" }
            val result = mutableListOf<IncomingSaleRow>()
            val warnings = mutableListOf<String>()
            rows.drop(1).forEachIndexed { offset, cells ->
                fun cell(name: String): String = cells.getOrNull(headerMap[name] ?: -1).orEmpty().trim()
                val code = cell("CODE")
                if (code.isBlank()) {
                    if (cells.any(String::isNotBlank)) warnings += "Row ${offset + 2}: empty Code; skipped."
                    return@forEachIndexed
                }
                val quantity = parseDecimal(cell("QUANTITY"))
                if (quantity == null) {
                    warnings += "Row ${offset + 2}: invalid Quantity; skipped."
                    return@forEachIndexed
                }
                val net = parseDecimal(cell("PRENETVALUE")) ?: BigDecimalZero
                result += IncomingSaleRow(
                    receiptNumber = cell("RECEIPTNUMBER"),
                    branch = cell("LOCATION"),
                    trxMonth = cell("TRXMONTH"),
                    trxDate = normalizeDate(cell("TRXDATE")),
                    trxTime = normalizeTime(cell("TRXTIME")),
                    membershipId = cell("MEMBERSHIPID"),
                    loyaltyName = cell("LOYALTYNAME"),
                    loyaltyPhone = cell("LOYALTYPHONE"),
                    itemCode = CodeNormalizer.normalize(code),
                    description = cell("DESCRIPTION"),
                    quantity = quantity,
                    preNetValue = net,
                    sourceFile = file.name,
                    nphiesPayerCode = cell("NPHIESPAYERCODE")
                )
            }
            return WorkbookReadResult(result, sheetPath.substringAfterLast('/'), rows.size - 1, warnings)
        }
    }

    fun readReferenceCodes(file: File): List<String> {
        require(file.isFile && file.length() > 0) { "ملف المرجع غير موجود أو فارغ." }
        ZipFile(file).use { zip ->
            validateWorkbookArchive(zip, file)
            val shared = readSharedStrings(zip)
            val styles = readZeroMasks(zip)
            val sheet = readSheet(zip, firstSheetPath(zip), shared, styles)
            val headerNames = setOf("CODE", "ITEMCODE", "PRODUCTCODE", "MATERIALCODE", "SKU", "MILKCODE", "MILKCODES", "MILKITEMCODE", "MILKPRODUCTCODE")
            return sheet.mapNotNull { row ->
                val raw = row.firstOrNull().orEmpty()
                val code = CodeNormalizer.normalize(raw)
                if (code.isBlank() || code in headerNames) null else code
            }.distinct().also { require(it.isNotEmpty()) { "لم يتم العثور على أكواد في العمود A." } }
        }
    }

    private fun validateWorkbookArchive(zip: ZipFile, file: File) {
        require(file.length() <= MAX_COMPRESSED_BYTES) { "Excel workbook exceeds the 50 MB safety limit." }
        var expanded = 0L
        val entries = zip.entries()
        while (entries.hasMoreElements()) {
            val entry = entries.nextElement()
            require(!entry.isDirectory) { "Unexpected directory entry in workbook archive." }
            require(entry.size >= 0 && entry.size <= MAX_ENTRY_BYTES) { "Workbook contains an oversized or invalid archive entry." }
            expanded += entry.size
            require(expanded <= MAX_EXPANDED_BYTES) { "Workbook expands beyond the safety limit." }
        }
    }

    private fun firstSheetPath(zip: ZipFile): String {
        val workbook = zip.getEntry("xl/workbook.xml") ?: error("ملف XLSX غير صالح: workbook.xml مفقود.")
        val rels = zip.getEntry("xl/_rels/workbook.xml.rels") ?: error("ملف XLSX غير صالح: علاقات الأوراق مفقودة.")
        val workbookXml = descendants(parseXml(zip.getInputStream(workbook))).firstOrNull { it.name == "sheet" }
            ?: error("لا توجد ورقة عمل في الملف.")
        val relationId = (workbookXml.attributes["r:id"] ?: workbookXml.attributes["id"]) ?: error("معرّف ورقة العمل مفقود.")
        val relation = descendants(parseXml(zip.getInputStream(rels))).firstOrNull {
            it.name == "Relationship" && it.attributes["Id"] == relationId
        } ?: error("تعذر تحديد مسار ورقة العمل.")
        val target = relation.attributes["Target"] ?: error("مسار ورقة العمل فارغ.")
        return URI("xl/workbook.xml").resolve(target).normalize().path.removePrefix("/")
    }

    private fun readSharedStrings(zip: ZipFile): List<String> {
        val entry = zip.getEntry("xl/sharedStrings.xml") ?: return emptyList()
        return descendants(parseXml(zip.getInputStream(entry))).filter { it.name == "si" }.map { si ->
            si.text
        }
    }

    private fun readZeroMasks(zip: ZipFile): List<String?> {
        val entry = zip.getEntry("xl/styles.xml") ?: return emptyList()
        val nodes = descendants(parseXml(zip.getInputStream(entry)))
        val customFormats = nodes.filter { it.name == "numFmt" }.associate {
            (it.attributes["numFmtId"] ?: "") to (it.attributes["formatCode"] ?: "")
        }
        val cellXfs = nodes.firstOrNull { it.name == "cellXfs" }?.children.orEmpty().filter { it.name == "xf" }
        return cellXfs.map { xf ->
            val id = xf.attributes["numFmtId"] ?: ""
            customFormats[id]
        }
    }

    private fun applyZeroMask(raw: String, mask: String?): String {
        if (mask.isNullOrBlank() || raw.isBlank()) return raw
        if (!raw.matches(Regex("\\d+"))) return raw
        if (!mask.matches(Regex("0+"))) return raw
        return raw.padStart(mask.length, '0')
    }

    private fun readSheet(zip: ZipFile, path: String, shared: List<String>, zeroMasks: List<String?>): List<List<String>> {
        val entry = zip.getEntry(path) ?: error("ورقة العمل غير موجودة: $path")
        val parsed = parseXml(zip.getInputStream(entry))
        val output = mutableListOf<List<String>>()
        descendants(parsed).filter { it.name == "row" }.forEach { row ->
            val cells = row.children.filter { it.name == "c" }
            val maxIndex = cells.maxOfOrNull { columnIndex(it.attributes["r"].orEmpty()) } ?: -1
            val values = MutableList(maxIndex + 1) { "" }
            cells.forEach { cell ->
                val index = columnIndex(cell.attributes["r"].orEmpty())
                if (index >= 0) {
                    val raw = cell.text
                    val value = when (cell.attributes["t"]) {
                        "s" -> shared.getOrNull(raw.toIntOrNull() ?: -1).orEmpty()
                        "inlineStr" -> cell.children.firstOrNull { it.name == "is" }?.text.orEmpty()
                        "b" -> if (raw == "1") "TRUE" else "FALSE"
                        else -> applyZeroMask(raw, zeroMasks.getOrNull(cell.attributes["s"]?.toIntOrNull() ?: 0))
                    }
                    values[index] = value.trim()
                }
            }
            output += values
        }
        return output
    }

    private data class Node(
        val name: String,
        val attributes: Map<String, String>,
        val text: String,
        val children: List<Node>
    )

    private fun descendants(nodes: List<Node>): List<Node> =
        nodes.flatMap { listOf(it) + descendants(it.children) }

    private fun parseXml(input: java.io.InputStream): List<Node> {
        input.use {
            val parser = XmlPullParserFactory.newInstance().newPullParser()
            parser.setFeature(XmlPullParser.FEATURE_PROCESS_DOCDECL, false)
            parser.setInput(it, "UTF-8")
            val roots = mutableListOf<Node>()
            val stack = ArrayDeque<MutableNode>()
            var event = parser.eventType
            while (event != XmlPullParser.END_DOCUMENT) {
                when (event) {
                    XmlPullParser.START_TAG -> {
                        val attrs = (0 until parser.attributeCount).associate { i -> parser.getAttributeName(i) to parser.getAttributeValue(i) }
                        stack.addLast(MutableNode(parser.name, attrs))
                    }
                    XmlPullParser.TEXT, XmlPullParser.CDSECT -> if (stack.isNotEmpty()) stack.last().text.append(parser.text)
                    XmlPullParser.END_TAG -> {
                        if (stack.isNotEmpty()) {
                            val node = stack.removeLast().freeze()
                            if (stack.isEmpty()) roots += node else stack.last().children += node
                        }
                    }
                }
                event = parser.nextToken()
            }
            return roots
        }
    }

    private class MutableNode(val name: String, val attributes: Map<String, String>) {
        val text = StringBuilder()
        val children = mutableListOf<Node>()
        fun freeze(): Node {
            val childNodes = children.toList()
            return Node(name, attributes, text.toString() + childNodes.joinToString("") { it.text }, childNodes)
        }
    }

    private fun columnIndex(reference: String): Int {
        val letters = reference.takeWhile(Char::isLetter).uppercase()
        if (letters.isBlank()) return -1
        var value = 0
        letters.forEach { value = value * 26 + (it - 'A' + 1) }
        return value - 1
    }

    private fun normalizeHeader(value: String): String =
        value.trim().filterNot(Char::isWhitespace).uppercase().replace("-", "").replace("_", "")

    private fun parseDecimal(value: String): java.math.BigDecimal? =
        value.trim().replace(",", "").toBigDecimalOrNull()

    private fun normalizeDate(value: String): String {
        val raw = value.trim()
        raw.toDoubleOrNull()?.let { serial ->
            return LocalDate.of(1899, 12, 30).plusDays(serial.toLong()).toString()
        }
        return RefillRules.parseDate(raw).toString()
    }

    private fun normalizeTime(value: String): String {
        val raw = value.trim()
        raw.toDoubleOrNull()?.let { serial ->
            val seconds = if (serial <= 1.0) (serial * 86400.0).toLong()
                else if (serial <= 24.0) (serial * 3600.0).toLong()
                else 86399L
            return LocalTime.ofSecondOfDay(seconds.coerceIn(0, 86399)).format(DateTimeFormatter.ofPattern("HH:mm:ss"))
        }
        return RefillRules.parseTime(raw).format(DateTimeFormatter.ofPattern("HH:mm:ss"))
    }

    companion object {
        private const val MAX_COMPRESSED_BYTES = 50L * 1024 * 1024
        private const val MAX_ENTRY_BYTES = 64L * 1024 * 1024
        private const val MAX_EXPANDED_BYTES = 128L * 1024 * 1024
        private val BigDecimalZero = java.math.BigDecimal.ZERO
    }
}
