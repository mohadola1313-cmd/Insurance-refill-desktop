package com.insurancerefill.android.data

import android.database.sqlite.SQLiteDatabase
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
class AndroidReferenceManagerRobolectricTest {
    @Test
    fun masterRefreshAddsNewCodesWithoutRemovingExistingAndLogsChanges() {
        val dbFile = File.createTempFile("phase3-reference-", ".db")
        val db = SQLiteDatabase.openOrCreateDatabase(dbFile, null)
        db.execSQL("CREATE TABLE BranchSnapshotMetadata(Id INTEGER PRIMARY KEY,Branch TEXT,FormatVersion TEXT)")
        db.execSQL("INSERT INTO BranchSnapshotMetadata VALUES(1,'P0661','1')")
        db.execSQL("CREATE TABLE MasterCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MilkCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MasterRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,AddedCount INTEGER,RemovedCount INTEGER,TotalCodes INTEGER)")
        db.execSQL("CREATE TABLE MilkRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,TotalCodes INTEGER)")
        db.execSQL("INSERT INTO MasterCodes VALUES('old 001','Keep old description','before')")
        val session = BranchDatabaseSession(db, dbFile, "P0661")
        session.use {
            val file = referenceWorkbook(listOf("Code", "00123", "NEW456"))
            val manager = AndroidReferenceManager(it)
            val first = manager.mergeMasterWorkbook(file)
            assertEquals(2, first.addedCodes)
            assertEquals(3, first.totalCodes)
            val second = manager.mergeMasterWorkbook(file)
            assertEquals(0, second.addedCodes)
            assertEquals(3, second.totalCodes)
            db.rawQuery("SELECT Description FROM MasterCodes WHERE Code='OLD001'", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Keep old description", cursor.getString(0))
            }
            db.rawQuery("SELECT COUNT(*) FROM MasterRefreshRuns", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals(2, cursor.getInt(0))
            }
        }
    }

    private fun referenceWorkbook(values: List<String>): File {
        val file = File.createTempFile("phase3-master-", ".xlsx")
        ZipOutputStream(file.outputStream()).use { zip ->
            put(zip, "xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Master" sheetId="1" r:id="rId1"/></sheets></workbook>""")
            put(zip, "xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""")
            val sheet = buildString {
                append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>")
                values.forEachIndexed { index, value ->
                    append("<row r=\"${index + 1}\"><c r=\"A${index + 1}\" t=\"inlineStr\"><is><t>$value</t></is></c></row>")
                }
                append("</sheetData></worksheet>")
            }
            put(zip, "xl/worksheets/sheet1.xml", sheet)
        }
        return file
    }

    private fun put(zip: ZipOutputStream, name: String, value: String) {
        zip.putNextEntry(ZipEntry(name))
        zip.write(value.toByteArray(Charsets.UTF_8))
        zip.closeEntry()
    }
}
