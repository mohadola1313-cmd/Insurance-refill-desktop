package com.insurancerefill.android.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class XlsxWorkbookReaderTest {
    @Test
    fun readsSharedStringsAndSalesRowsFromNestedWorksheetXml() {
        val file = workbook(
            sharedStrings = listOf(
                "Location", "Receipt Number", "Trx Month", "Trx Date", "Trx Time",
                "Membership ID", "Loyalty Name", "Loyalty Phone", "Code", "Description",
                "Quantity", "Pre-Net Value", "Nphies Payer Code",
                "P0661", "R-01", "2026-12", "2026-12-01", "10:30:00",
                "MEM-01", "Customer", "0500000000", "000123", "Product", "PAYER"
            ),
            sheet = """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1"></row>
                    <row r="2">
                      ${(0..12).joinToString("") { col -> sharedCell("${column(col)}2", itos(col)) }}
                    </row>
                    <row r="3">
                      ${(13..20).mapIndexed { index, value -> sharedCell("${column(index)}3", value) }.joinToString("")}
                      ${sharedCell("I3", 21)}
                      ${sharedCell("J3", 22)}
                      ${numericCell("K3", "2")}
                      ${numericCell("L3", "1.5")}
                      ${sharedCell("M3", 23)}
                    </row>
                  </sheetData>
                </worksheet>
            """.trimIndent()
        )
        val result = XlsxWorkbookReader().readSales(file)
        assertEquals("sheet1.xml", result.worksheetName)
        assertEquals(1, result.dataRowCount)
        assertEquals(1, result.rows.size)
        assertEquals("P0661", result.rows.single().branch)
        assertEquals("000123", result.rows.single().itemCode)
        assertEquals("2026-12-01", result.rows.single().trxDate)
        assertEquals("10:30:00", result.rows.single().trxTime)
        assertEquals("2", result.rows.single().quantity.toPlainString())
        assertTrue(result.warnings.isEmpty())
        file.delete()
    }

    @Test
    fun readsReferenceCodesFromFirstColumnAndSkipsHeader() {
        val file = workbook(
            sharedStrings = listOf("Code", "000123", "ABC-01"),
            sheet = """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1">${sharedCell("A1", 0)}</row>
                    <row r="2">${sharedCell("A2", 1)}</row>
                    <row r="3">${sharedCell("A3", 2)}</row>
                  </sheetData>
                </worksheet>
            """.trimIndent()
        )
        assertEquals(listOf("000123", "ABC-01"), XlsxWorkbookReader().readReferenceCodes(file))
        file.delete()
    }

    private fun workbook(sharedStrings: List<String>, sheet: String): File {
        val file = File.createTempFile("xlsx-reader-", ".xlsx")
        ZipOutputStream(file.outputStream()).use { zip ->
            fun entry(name: String, value: String) {
                zip.putNextEntry(ZipEntry(name))
                zip.write(value.toByteArray(Charsets.UTF_8))
                zip.closeEntry()
            }
            entry(
                "xl/workbook.xml",
                """<workbook xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Sales" sheetId="1" r:id="rId1"/></sheets></workbook>"""
            )
            entry(
                "xl/_rels/workbook.xml.rels",
                """<Relationships><Relationship Id="rId1" Target="worksheets/sheet1.xml" Type="worksheet"/></Relationships>"""
            )
            entry(
                "xl/sharedStrings.xml",
                "<sst>" + sharedStrings.joinToString("") { "<si><r><t>$it</t></r></si>" } + "</sst>"
            )
            entry("xl/worksheets/sheet1.xml", sheet)
        }
        return file
    }

    private fun sharedCell(ref: String, index: Int) = """<c r="$ref" t="s"><v>$index</v></c>"""
    private fun numericCell(ref: String, value: String) = """<c r="$ref"><v>$value</v></c>"""
    private fun column(index: Int): String {
        var n = index + 1
        var result = ""
        while (n > 0) {
            val r = (n - 1) % 26
            result = ('A' + r) + result
            n = (n - 1) / 26
        }
        return result
    }
    private fun itos(index: Int) = index
}
