package com.insurancerefill.android.data

import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class XlsxWorkbookReaderRobolectricTest {
    @Test
    fun readsDesktopSalesHeadersAndRowsFromNativeXlsx() {
        val file = workbook(
            listOf(
                listOf("Location","Receipt Number","Trx Month","Trx Date","Trx Time","Membership ID","Loyalty Name","Loyalty Phone","Code","Description","Quantity","Pre-Net Value","Nphies Payer Code"),
                listOf("P0661","R-1","2026-12","2026-12-01","10:30:00","MEM-1","Test Customer","0500000000","00123","Product","2.5","19.75","PAY-1")
            )
        )
        val result = XlsxWorkbookReader().readSales(file)
        assertEquals(1, result.rows.size)
        assertEquals("00123", result.rows.single().itemCode)
        assertEquals("2026-12-01", result.rows.single().trxDate)
        assertEquals("10:30:00", result.rows.single().trxTime)
        assertEquals("19.75", result.rows.single().preNetValue.toPlainString())
        assertEquals("PAY-1", result.rows.single().nphiesPayerCode)
    }

    @Test
    fun readsMasterAndMilkReferenceCodesFromColumnA() {
        val file = workbook(listOf(listOf("Code"), listOf("00123"), listOf(" milk 01 "), listOf("00123")))
        assertEquals(listOf("00123", "MILK01"), XlsxWorkbookReader().readReferenceCodes(file).sorted())
    }

    private fun workbook(rows: List<List<String>>): File {
        val file = File.createTempFile("phase3-xlsx-", ".xlsx")
        ZipOutputStream(file.outputStream()).use { zip ->
            put(zip, "xl/workbook.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Sales" sheetId="1" r:id="rId1"/></sheets></workbook>""")
            put(zip, "xl/_rels/workbook.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""")
            val sheet = buildString {
                append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""")
                rows.forEachIndexed { rowIndex, row ->
                    append("<row r=\"${rowIndex + 1}\">")
                    row.forEachIndexed { colIndex, value ->
                        val ref = columnName(colIndex) + (rowIndex + 1)
                        append("<c r=\"$ref\" t=\"inlineStr\"><is><t>")
                        append(value.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;"))
                        append("</t></is></c>")
                    }
                    append("</row>")
                }
                append("</sheetData></worksheet>")
            }
            put(zip, "xl/worksheets/sheet1.xml", sheet)
        }
        return file
    }

    private fun columnName(index: Int): String {
        var value = index + 1
        var result = ""
        while (value > 0) {
            val remainder = (value - 1) % 26
            result = ('A' + remainder) + result
            value = (value - 1) / 26
        }
        return result
    }

    private fun put(zip: ZipOutputStream, name: String, value: String) {
        zip.putNextEntry(ZipEntry(name))
        zip.write(value.toByteArray(Charsets.UTF_8))
        zip.closeEntry()
    }
}
