package com.insurancerefill.android.data

import org.xmlpull.v1.XmlPullParser
import org.xmlpull.v1.XmlPullParserFactory
import java.io.File
import java.io.InputStream
import java.math.BigDecimal
import java.nio.file.Paths
import java.time.LocalDate
import java.time.LocalTime
import java.time.format.DateTimeFormatter
import java.util.Locale
import java.util.zip.ZipFile

/**
 * Dependency-free OOXML reader for the first worksheet.
 * Formula cells use their cached values; formulas are never recalculated.
 */
class XlsxWorkbookReader {
    companion object {
        private const val MAX_COMPRESSED_BYTES = 64L * 1024 * 1024
        private const val MAX_EXPANDED_BYTES = 128L * 1024 * 1024
        private const val MAX_ENTRY_BYTES = 64L * 1024 * 1024
        private const val MAX_ZIP_ENTRIES = 2048
        private const val MAX_XML_NODES = 1_000_000
        private const val MAX_XML_DEPTH = 128
        private const val MAX_ROWS = 250_000
        private const val MAX_COLUMNS = 512
        private const val MAX_CELLS = 3_000_000
        private const val MAX_SHARED_STRINGS = 500_000
        private const val MAX_SHARED_TEXT_CHARS = 32 * 1024 * 1024
        private const val MAX_CELL_TEXT_CHARS = 100_000
    }

    fun readSales(file: File): WorkbookReadResult {
        require(file.isFile && file.length() > 0) { "ملف Excel غير موجود أو فارغ." }
        ZipFile(file).use { zip ->
            validateArchive(file, zip)
            val shared = readSharedStrings(zip)
            val numberFormats = readNumberFormats(zip)
            val sheetPath = firstSheetPath(zip)
            val rows = readSheet(zip, sheetPath, shared, numberFormats)
            val headerRowIndex = rows.indexOfFirst { row -> row.any(String::isNotBlank) }
            require(headerRowIndex >= 0) { "ورقة العمل فارغة." }

            val headerMap = rows[headerRowIndex].mapIndexedNotNull { index, value ->
                val key = normalizeHeader(value)
                if (key.isBlank()) null else key to index
            }.toMap()
            val required = listOf(
                "LOCATION", "RECEIPTNUMBER", "TRXMONTH", "TRXDATE", "TRXTIME",
                "MEMBERSHIPID", "LOYALTYNAME", "LOYALTYPHONE", "CODE",
                "DESCRIPTION", "QUANTITY", "PRENETVALUE"
            )
            val missing = required.filterNot(headerMap::containsKey)
            require(missing.isEmpty()) {
                "أعمدة ملف المبيعات غير مكتملة: ${missing.joinToString()}"
            }

            val result = mutableListOf<IncomingSaleRow>()
            val warnings = mutableListOf<String>()
            rows.drop(headerRowIndex + 1).forEachIndexed { offset, cells ->
                val sourceRowNumber = offset + headerRowIndex + 2
                fun cell(name: String): String = cells.getOrNull(headerMap[name] ?: -1).orEmpty().trim()
                val code = cell("CODE")
                if (code.isBlank()) {
                    if (cells.any(String::isNotBlank)) warnings += "Row $sourceRowNumber: empty Code; skipped."
                    return@forEachIndexed
                }
                val quantity = parseDecimal(cell("QUANTITY"))
                if (quantity == null) {
                    warnings += "Row $sourceRowNumber: invalid Quantity; skipped."
                    return@forEachIndexed
                }
                val net = parseDecimal(cell("PRENETVALUE")) ?: BigDecimal.ZERO
                val rawDate = cell("TRXDATE")
                val rawTime = cell("TRXTIME")
                val normalizedDate = runCatching { normalizeDate(rawDate) }.getOrElse {
                    warnings += "Row $sourceRowNumber: invalid Trx Date; row retained for preview rejection."
                    rawDate
                }
                val normalizedTime = runCatching { normalizeTime(rawTime) }.getOrElse {
                    warnings += "Row $sourceRowNumber: invalid Trx Time; row retained for preview rejection."
                    rawTime
                }
                result += IncomingSaleRow(
                    receiptNumber = cell("RECEIPTNUMBER"),
                    branch = cell("LOCATION"),
                    trxMonth = cell("TRXMONTH"),
                    trxDate = normalizedDate,
                    trxTime = normalizedTime,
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
            return WorkbookReadResult(
                result,
                sheetPath.substringAfterLast('/'),
                rows.size - headerRowIndex - 1,
                warnings
            )
        }
    }

    /** Reference workbooks use column A; existing codes are read before merge/replace. */
    fun readReferenceCodes(file: File): List<String> {
        require(file.isFile && file.length() > 0) { "ملف المرجع غير موجود أو فارغ." }
        ZipFile(file).use { zip ->
            validateArchive(file, zip)
            val shared = readSharedStrings(zip)
            val numberFormats = readNumberFormats(zip)
            val rows = readSheet(zip, firstSheetPath(zip), shared, numberFormats)
            val headerNames = setOf(
                "CODE", "ITEMCODE", "PRODUCTCODE", "MATERIALCODE", "SKU",
                "MILKCODE", "MILKCODES", "MILKITEMCODE", "MILKPRODUCTCODE"
            )
            return rows.mapNotNull { row ->
                val code = CodeNormalizer.normalize(row.firstOrNull())
                if (code.isBlank() || code in headerNames) null else code
            }.distinct().also {
                require(it.isNotEmpty()) { "لم يتم العثور على أكواد في العمود A." }
            }
        }
    }

    private fun validateArchive(file: File, zip: ZipFile) {
        require(file.length() <= MAX_COMPRESSED_BYTES) {
            "ملف Excel أكبر من الحد المسموح به (64 MB)."
        }
        var entries = 0
        var expandedBytes = 0L
        val enumeration = zip.entries()
        while (enumeration.hasMoreElements()) {
            val entry = enumeration.nextElement()
            entries++
            require(entries <= MAX_ZIP_ENTRIES) { "ملف Excel يحتوي على عدد غير طبيعي من المكونات." }
            val size = entry.size
            require(size >= 0L && size <= MAX_ENTRY_BYTES) {
                "أحد مكونات ملف Excel يتجاوز الحد الآمن للحجم."
            }
            expandedBytes += size
            require(expandedBytes <= MAX_EXPANDED_BYTES) {
                "الحجم الداخلي المضغوط لملف Excel يتجاوز الحد الآمن."
            }
        }
    }

    private fun firstSheetPath(zip: ZipFile): String {
        val workbookEntry = zip.getEntry("xl/workbook.xml")
            ?: error("ملف XLSX غير صالح: workbook.xml مفقود.")
        val relsEntry = zip.getEntry("xl/_rels/workbook.xml.rels")
            ?: error("ملف XLSX غير صالح: علاقات الأوراق مفقودة.")
        val workbook = parseXml(zip.getInputStream(workbookEntry))
        val sheet = descendants(workbook).firstOrNull { it.name == "sheet" }
            ?: error("لا توجد ورقة عمل في الملف.")
        val relationId = sheet.attributes.entries.firstOrNull {
            it.key == "id" || it.key.endsWith(":id")
        }?.value ?: error("معرّف ورقة العمل مفقود.")
        val relationships = parseXml(zip.getInputStream(relsEntry))
        val relationship = descendants(relationships).firstOrNull {
            it.name == "Relationship" && it.attributes["Id"] == relationId
        } ?: error("تعذر تحديد مسار ورقة العمل.")
        val target = relationship.attributes["Target"] ?: error("مسار ورقة العمل فارغ.")
        val resolved = if (target.startsWith("/")) {
            target.removePrefix("/")
        } else {
            Paths.get("xl").resolve(target).normalize().toString().replace('\\', '/')
        }
        require(!resolved.startsWith("../") && !resolved.startsWith("/")) {
            "مسار ورقة العمل خارج حزمة XLSX."
        }
        return resolved
    }

    private fun readSharedStrings(zip: ZipFile): List<String> {
        val entry = zip.getEntry("xl/sharedStrings.xml") ?: return emptyList()
        zip.getInputStream(entry).use { input ->
            val parser = newXmlParser(input)
            val result = ArrayList<String>()
            val value = StringBuilder()
            var insideItem = false
            var insideText = false
            var totalTextChars = 0
            var event = parser.eventType
            while (event != XmlPullParser.END_DOCUMENT) {
                when (event) {
                    XmlPullParser.START_TAG -> when (parser.name) {
                        "si" -> {
                            insideItem = true
                            value.setLength(0)
                        }
                        "t" -> if (insideItem) insideText = true
                    }
                    XmlPullParser.TEXT, XmlPullParser.CDSECT -> if (insideItem && insideText) {
                        value.append(parser.text)
                        require(value.length <= MAX_CELL_TEXT_CHARS) {
                            "أحد النصوص داخل ملف Excel يتجاوز الحد الآمن."
                        }
                    }
                    XmlPullParser.END_TAG -> when (parser.name) {
                        "t" -> insideText = false
                        "si" -> if (insideItem) {
                            totalTextChars += value.length
                            require(result.size < MAX_SHARED_STRINGS && totalTextChars <= MAX_SHARED_TEXT_CHARS) {
                                "قائمة النصوص المشتركة في Excel تتجاوز الحد الآمن."
                            }
                            result += value.toString()
                            insideItem = false
                        }
                    }
                }
                event = parser.nextToken()
            }
            return result
        }
    }

    private fun readNumberFormats(zip: ZipFile): Map<Int, String> {
        val entry = zip.getEntry("xl/styles.xml") ?: return emptyMap()
        val root = parseXml(zip.getInputStream(entry))
        val customFormats = descendants(root).filter { it.name == "numFmt" }.mapNotNull { node ->
            val id = node.attributes["numFmtId"]?.toIntOrNull() ?: return@mapNotNull null
            val format = node.attributes["formatCode"] ?: return@mapNotNull null
            id to format
        }.toMap()
        val builtInFormats = mapOf(
            1 to "0", 2 to "0.00", 9 to "0%", 10 to "0.00%",
            14 to "mm-dd-yy", 15 to "d-mmm-yy", 16 to "d-mmm",
            17 to "mmm-yy", 18 to "h:mm AM/PM", 19 to "h:mm:ss AM/PM",
            20 to "h:mm", 21 to "h:mm:ss", 22 to "m/d/yy h:mm"
        )
        val xfs = descendants(root).firstOrNull { it.name == "cellXfs" }?.children
            ?.filter { it.name == "xf" }.orEmpty()
        return xfs.mapIndexedNotNull { styleIndex, xf ->
            val id = xf.attributes["numFmtId"]?.toIntOrNull() ?: 0
            val format = customFormats[id] ?: builtInFormats[id]
            if (format == null) null else styleIndex to format
        }.toMap()
    }

    private fun readSheet(
        zip: ZipFile,
        path: String,
        shared: List<String>,
        numberFormats: Map<Int, String>
    ): List<List<String>> {
        val entry = zip.getEntry(path) ?: error("ورقة العمل غير موجودة: $path")
        zip.getInputStream(entry).use { input ->
            val parser = newXmlParser(input)
            val result = ArrayList<List<String>>()
            var rowValues: MutableMap<Int, String>? = null
            var cellIndex = -1
            var cellType = ""
            var cellStyle: Int? = null
            var captureValue = false
            var captureInlineText = false
            var cellText = StringBuilder()
            var cellCount = 0
            var event = parser.eventType
            while (event != XmlPullParser.END_DOCUMENT) {
                when (event) {
                    XmlPullParser.START_TAG -> when (parser.name) {
                        "row" -> {
                            require(rowValues == null) { "بنية ورقة Excel غير صالحة: صف متداخل." }
                            rowValues = linkedMapOf()
                        }
                        "c" -> if (rowValues != null) {
                            cellIndex = columnIndex(parser.getAttributeValue(null, "r").orEmpty())
                            cellType = parser.getAttributeValue(null, "t").orEmpty()
                            cellStyle = parser.getAttributeValue(null, "s")?.toIntOrNull()
                            cellText = StringBuilder()
                            cellCount++
                            require(cellCount <= MAX_CELLS) { "عدد خلايا Excel يتجاوز الحد الآمن." }
                            if (cellIndex >= 0) require(cellIndex < MAX_COLUMNS) {
                                "ورقة Excel تحتوي على عمود يتجاوز الحد المسموح."
                            }
                        }
                        "v" -> if (cellIndex >= 0) captureValue = true
                        "t" -> if (cellIndex >= 0 && cellType == "inlineStr") captureInlineText = true
                    }
                    XmlPullParser.TEXT, XmlPullParser.CDSECT -> if (captureValue || captureInlineText) {
                        cellText.append(parser.text)
                        require(cellText.length <= MAX_CELL_TEXT_CHARS) {
                            "إحدى خلايا Excel تتجاوز الحد الآمن للنص."
                        }
                    }
                    XmlPullParser.END_TAG -> when (parser.name) {
                        "v" -> captureValue = false
                        "t" -> captureInlineText = false
                        "c" -> if (cellIndex >= 0) {
                            val raw = cellText.toString()
                            val value = when (cellType) {
                                "s" -> shared.getOrNull(raw.toIntOrNull() ?: -1).orEmpty()
                                "inlineStr" -> raw
                                "b" -> if (raw == "1") "TRUE" else "FALSE"
                                else -> applyZeroMask(raw, numberFormats[cellStyle])
                            }
                            rowValues?.set(cellIndex, value.trim())
                            cellIndex = -1
                            cellType = ""
                            cellStyle = null
                            captureValue = false
                            captureInlineText = false
                        }
                        "row" -> {
                            val current = rowValues ?: error("بنية ورقة Excel غير صالحة: نهاية صف دون بداية.")
                            val maxIndex = current.keys.maxOrNull() ?: -1
                            val values = MutableList(maxIndex + 1) { "" }
                            current.forEach { (index, value) -> values[index] = value }
                            result += values
                            require(result.size <= MAX_ROWS) { "عدد صفوف Excel يتجاوز الحد الآمن (250,000)." }
                            rowValues = null
                        }
                    }
                }
                event = parser.nextToken()
            }
            return result
        }
    }

    private data class Node(
        val name: String,
        val attributes: Map<String, String>,
        val text: String,
        val children: List<Node>
    )

    private fun newXmlParser(input: InputStream): XmlPullParser {
        val parser = XmlPullParserFactory.newInstance().newPullParser()
        runCatching { parser.setFeature(XmlPullParser.FEATURE_PROCESS_DOCDECL, false) }
        parser.setInput(input, "UTF-8")
        return parser
    }

    private fun parseXml(input: InputStream): Node {
        input.use {
            val parser = newXmlParser(it)
            val stack = ArrayDeque<MutableNode>()
            var root: Node? = null
            var event = parser.eventType
            var nodeCount = 0
            while (event != XmlPullParser.END_DOCUMENT) {
                when (event) {
                    XmlPullParser.START_TAG -> {
                        nodeCount++
                        require(nodeCount <= MAX_XML_NODES && stack.size < MAX_XML_DEPTH) {
                            "ملف Excel يحتوي على بنية XML أكبر من الحد الآمن."
                        }
                        val attrs = (0 until parser.attributeCount).associate { i ->
                            val prefix = parser.getAttributePrefix(i)
                            val name = parser.getAttributeName(i)
                            (if (prefix.isNullOrBlank()) name else "$prefix:$name") to parser.getAttributeValue(i)
                        }
                        stack.addLast(MutableNode(parser.name, attrs))
                    }
                    XmlPullParser.TEXT, XmlPullParser.CDSECT -> if (stack.isNotEmpty()) {
                        stack.last().text.append(parser.text)
                    }
                    XmlPullParser.END_TAG -> if (stack.isNotEmpty()) {
                        val node = stack.removeLast().freeze()
                        if (stack.isEmpty()) root = node else stack.last().children += node
                    }
                }
                event = parser.nextToken()
            }
            return root ?: error("XML document is empty.")
        }
    }

    private class MutableNode(val name: String, val attributes: Map<String, String>) {
        val text = StringBuilder()
        val children = mutableListOf<Node>()
        fun freeze() = Node(name, attributes, text.toString(), children.toList())
    }

    private fun descendants(node: Node): Sequence<Node> = sequence {
        yield(node)
        node.children.forEach { yieldAll(descendants(it)) }
    }

    private fun textContent(node: Node): String =
        buildString {
            append(node.text)
            node.children.forEach { append(textContent(it)) }
        }

    private fun applyZeroMask(raw: String, format: String?): String {
        if (raw.isBlank() || format.isNullOrBlank() || !format.matches(Regex("0+"))) return raw
        val numeric = raw.toBigDecimalOrNull() ?: return raw
        if (numeric.stripTrailingZeros().scale() > 0) return raw
        val integer = numeric.toBigInteger().toString()
        val negative = integer.startsWith("-")
        val digits = if (negative) integer.drop(1) else integer
        val padded = digits.padStart(format.length, '0')
        return if (negative) "-$padded" else padded
    }

    private fun columnIndex(reference: String): Int {
        val letters = reference.takeWhile(Char::isLetter).uppercase(Locale.ROOT)
        if (letters.isBlank()) return -1
        var value = 0
        letters.forEach { value = value * 26 + (it - 'A' + 1) }
        return value - 1
    }

    private fun normalizeHeader(value: String): String =
        value.trim().filterNot(Char::isWhitespace).uppercase(Locale.ROOT)
            .replace("-", "").replace("_", "")

    private fun parseDecimal(value: String): BigDecimal? {
        val raw = value.trim().replace("\u00A0", "").replace(" ", "")
        if (raw.isBlank()) return null
        val comma = raw.lastIndexOf(',')
        val dot = raw.lastIndexOf('.')
        val normalized = when {
            comma >= 0 && dot >= 0 -> {
                val decimal = if (comma > dot) ',' else '.'
                val grouping = if (decimal == ',') '.' else ','
                raw.replace(grouping.toString(), "").replace(decimal, '.')
            }
            comma >= 0 -> {
                val fractionalDigits = raw.length - comma - 1
                if (fractionalDigits in 1..2) raw.replace(',', '.')
                else raw.replace(",", "")
            }
            else -> raw
        }
        return normalized.toBigDecimalOrNull()
    }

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
            val seconds = (serial * 86400.0).toLong().coerceIn(0, 86399)
            return LocalTime.ofSecondOfDay(seconds).format(DateTimeFormatter.ofPattern("HH:mm:ss", Locale.ROOT))
        }
        return RefillRules.parseTime(raw).format(DateTimeFormatter.ofPattern("HH:mm:ss", Locale.ROOT))
    }
}
