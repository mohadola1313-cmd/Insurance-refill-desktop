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
    fun masterPreviewComparesThenReplacesCodesAndLogsAddedRemovedWithoutTouchingSales() {
        val dbFile = File.createTempFile("phase3-reference-", ".db")
        val db = SQLiteDatabase.openOrCreateDatabase(dbFile, null)
        db.execSQL("CREATE TABLE BranchSnapshotMetadata(Id INTEGER PRIMARY KEY,Branch TEXT,FormatVersion TEXT)")
        db.execSQL("INSERT INTO BranchSnapshotMetadata VALUES(1,'P0661','1')")
        db.execSQL("CREATE TABLE MasterCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MilkCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MasterRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,AddedCount INTEGER,RemovedCount INTEGER,TotalCodes INTEGER)")
        db.execSQL("CREATE TABLE MilkRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,TotalCodes INTEGER)")
        db.execSQL("CREATE TABLE PurchaseLines(PurchaseLineKey TEXT PRIMARY KEY,Branch TEXT)")
        db.execSQL("CREATE TABLE FollowUp(FollowUpKey TEXT PRIMARY KEY,Branch TEXT,Notes TEXT)")
        db.execSQL("CREATE TABLE PurchaseLineOverrides(PurchaseLineKey TEXT PRIMARY KEY,ModifiedStatus TEXT)")
        db.execSQL("CREATE TABLE SavedPrescriptions(Id TEXT PRIMARY KEY,Branch TEXT)")
        db.execSQL("INSERT INTO MasterCodes VALUES('old 001','Keep old description','before')")
        db.execSQL("INSERT INTO MasterCodes VALUES('REMOVE01',NULL,'before')")
        db.execSQL("INSERT INTO PurchaseLines VALUES('historical-line','P0661')")
        db.execSQL("INSERT INTO FollowUp VALUES('historical-follow','P0661','keep')")
        db.execSQL("INSERT INTO PurchaseLineOverrides VALUES('historical-line','Complete')")
        db.execSQL("INSERT INTO SavedPrescriptions VALUES('historical-rx','P0661')")
        val session = BranchDatabaseSession(db, dbFile, "P0661")
        session.use {
            val file = referenceWorkbook(listOf("Code", "old 001", "00123", "NEW456"))
            val manager = AndroidReferenceManager(it)
            val firstPreview = manager.previewMasterWorkbook(file)
            assertEquals(2, firstPreview.addedCodes.size)
            assertEquals(1, firstPreview.removedCodes.size)
            assertEquals(1, firstPreview.unchangedCount)
            assertEquals(listOf("REMOVE01"), firstPreview.removedCodes)

            val first = manager.replaceMasterWorkbook(file, firstPreview)
            assertEquals(3, first.totalCodes)
            assertEquals(2, first.addedCodes)
            assertEquals(1, first.removedCodes)
            db.rawQuery("SELECT Description FROM MasterCodes WHERE Code='OLD001'", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertTrue(cursor.isNull(0))
            }
            db.rawQuery("SELECT COUNT(*) FROM MasterCodes WHERE Code='REMOVE01'", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals(0, cursor.getInt(0))
            }
            assertEquals(1L, count(db, "PurchaseLines"))
            assertEquals(1L, count(db, "FollowUp"))
            assertEquals(1L, count(db, "PurchaseLineOverrides"))
            assertEquals(1L, count(db, "SavedPrescriptions"))

            val secondPreview = manager.previewMasterWorkbook(file)
            assertEquals(0, secondPreview.addedCodes.size)
            assertEquals(0, secondPreview.removedCodes.size)
            assertEquals(3, secondPreview.unchangedCount)
            manager.replaceMasterWorkbook(file, secondPreview)
            db.rawQuery("SELECT AddedCount,RemovedCount,TotalCodes FROM MasterRefreshRuns ORDER BY Id DESC LIMIT 1", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals(0, cursor.getInt(0))
                assertEquals(0, cursor.getInt(1))
                assertEquals(3, cursor.getInt(2))
            }
            assertEquals(2L, count(db, "MasterRefreshRuns"))
        }
    }

    @Test
    fun milkRefreshSupportsDesktopMergeAndReplaceModes() {
        val dbFile = File.createTempFile("phase3-milk-reference-", ".db")
        val db = SQLiteDatabase.openOrCreateDatabase(dbFile, null)
        db.execSQL("CREATE TABLE BranchSnapshotMetadata(Id INTEGER PRIMARY KEY,Branch TEXT,FormatVersion TEXT)")
        db.execSQL("INSERT INTO BranchSnapshotMetadata VALUES(1,'P0661','1')")
        db.execSQL("CREATE TABLE MasterCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MilkCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MasterRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,AddedCount INTEGER,RemovedCount INTEGER,TotalCodes INTEGER)")
        db.execSQL("CREATE TABLE MilkRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,TotalCodes INTEGER)")
        db.execSQL("INSERT INTO MilkCodes VALUES('LEGACY01','legacy description','before')")
        db.execSQL("INSERT INTO MilkCodes VALUES('MILK001','old description','before')")
        val session = BranchDatabaseSession(db, dbFile, "P0661")
        session.use {
            val file = referenceWorkbook(listOf("Code", "MILK001", "NEWMILK"))
            val manager = AndroidReferenceManager(it)
            val mergePreview = manager.previewMilkWorkbook(file, preserveExisting = true)
            assertEquals(1, mergePreview.addedCodes.size)
            assertTrue(mergePreview.removedCodes.isEmpty())
            val merged = manager.refreshMilkWorkbook(file, mergePreview)
            assertEquals(3, merged.totalCodes)
            assertEquals(1, count(db, "MilkCodes WHERE Code='LEGACY01'").toInt())

            val replacePreview = manager.previewMilkWorkbook(file, preserveExisting = false)
            assertEquals(listOf("LEGACY01"), replacePreview.removedCodes)
            val replaced = manager.refreshMilkWorkbook(file, replacePreview)
            assertEquals(2, replaced.totalCodes)
            assertEquals(1, replaced.removedCodes)
            assertEquals(0L, count(db, "MilkCodes WHERE Code='LEGACY01'"))
            assertEquals(2L, count(db, "MilkRefreshRuns"))
        }
    }

    @Test
    fun masterReplacementRollsBackCompletelyWhenHistoryWriteFails() {
        val dbFile = File.createTempFile("phase3-master-rollback-", ".db")
        val db = SQLiteDatabase.openOrCreateDatabase(dbFile, null)
        db.execSQL("CREATE TABLE BranchSnapshotMetadata(Id INTEGER PRIMARY KEY,Branch TEXT,FormatVersion TEXT)")
        db.execSQL("INSERT INTO BranchSnapshotMetadata VALUES(1,'P0661','1')")
        db.execSQL("CREATE TABLE MasterCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MilkCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MasterRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,AddedCount INTEGER,RemovedCount INTEGER,TotalCodes INTEGER)")
        db.execSQL("CREATE TABLE MilkRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT,SourceFile TEXT,TotalCodes INTEGER)")
        db.execSQL("INSERT INTO MasterCodes VALUES('OLD001',NULL,'before')")
        db.execSQL("""CREATE TRIGGER fail_master_history BEFORE INSERT ON MasterRefreshRuns
            BEGIN SELECT RAISE(ABORT, 'forced history failure'); END;""")
        val session = BranchDatabaseSession(db, dbFile, "P0661")
        session.use {
            val file = referenceWorkbook(listOf("Code", "NEW001"))
            val manager = AndroidReferenceManager(it)
            val preview = manager.previewMasterWorkbook(file)
            try {
                manager.replaceMasterWorkbook(file, preview)
                fail("Forced history failure should abort reference replacement")
            } catch (_: android.database.sqlite.SQLiteException) {
                // Expected: both the reference replacement and history insert share one transaction.
            }
            assertEquals(1L, count(db, "MasterCodes WHERE Code='OLD001'"))
            assertEquals(0L, count(db, "MasterCodes WHERE Code='NEW001'"))
            assertEquals(0L, count(db, "MasterRefreshRuns"))
        }
    }

    private fun count(db: SQLiteDatabase, tableOrWhere: String): Long =
        db.rawQuery("SELECT COUNT(*) FROM $tableOrWhere", null).use { it.moveToFirst(); it.getLong(0) }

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
