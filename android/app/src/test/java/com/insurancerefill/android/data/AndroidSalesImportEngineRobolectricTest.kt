package com.insurancerefill.android.data

import android.database.sqlite.SQLiteDatabase
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.math.BigDecimal
import java.time.LocalDate

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class AndroidSalesImportEngineRobolectricTest {
    @Test
    fun usesDesktop208KeysAndDueDateBoundaries() {
        assertEquals(
            "M-1|2026-12-01 10:00:00|P0661|ABC001",
            RefillRules.purchaseLineKey("M-1", "2026-12-01 10:00:00", "p0661", " abc001 ")
        )
        assertEquals(
            "M-1|2026-12-01 10:00:00|P0661",
            RefillRules.invoiceKey("M-1", "2026-12-01 10:00:00", "p0661")
        )
        assertEquals(LocalDate.parse("2026-12-29"), RefillRules.dueDate(
            LocalDate.parse("2026-12-01"), false, BigDecimal.ZERO, BigDecimal("1.5")
        ))
        assertEquals(LocalDate.parse("2027-01-26"), RefillRules.dueDate(
            LocalDate.parse("2026-12-01"), false, BigDecimal.ZERO, BigDecimal("2.5")
        ))
        assertEquals(LocalDate.parse("2027-02-23"), RefillRules.dueDate(
            LocalDate.parse("2026-12-01"), false, BigDecimal.ZERO, BigDecimal("2.51")
        ))
        assertEquals(LocalDate.parse("2026-12-15"), RefillRules.dueDate(
            LocalDate.parse("2026-12-01"), true, BigDecimal("5"), BigDecimal.ZERO
        ))
        assertEquals(LocalDate.parse("2026-12-29"), RefillRules.dueDate(
            LocalDate.parse("2026-12-01"), true, BigDecimal("10"), BigDecimal.ZERO
        ))
    }

    @Test
    fun mergesDuplicateLinesRecalculatesInvoiceAndPreservesManualFollowUpFields() {
        val session = newSession()
        session.use {
            val db = it.database
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC001',NULL,'now')")
            db.execSQL("INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('MILK01',NULL,'now')")
            val invoice = RefillRules.invoiceKey("MEM-1", "2026-12-01 10:00:00", "P0661")
            db.execSQL(
                """INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,Action,Notes,ModifiedStatus,ModifiedDueDate,Updated,UpdatedBy)
                   VALUES(?,?,?,?,?,?,?,?,?)""",
                arrayOf(invoice, invoice, "P0661", "Contacted", "Keep these notes", "Complete", "2027-01-15", "yesterday", "operator")
            )
            db.execSQL(
                """INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Quantity,TrxDate,TrxTime,AutoStatus)
                   VALUES('old-line','old-invoice','MEM-1','2026-11-01 10:00:00','P0661','ABC001',1,'2026-11-01','10:00:00','Incomplete')"""
            )
            db.execSQL("INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy) VALUES('old-line','Incomplete','2027-01-01','yesterday','operator')")
            db.execSQL(
                """INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Quantity,TrxDate,TrxTime,AutoStatus)
                   VALUES('unrelated-old','unrelated-invoice-old','OTHER-MEMBER','2026-10-01 10:00:00','P0661','UNRELATED',1,'','','Incomplete')"""
            )
            db.execSQL(
                """INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Quantity,TrxDate,TrxTime,AutoStatus)
                   VALUES('unrelated-new','unrelated-invoice-new','OTHER-MEMBER','2026-11-01 10:00:00','P0661','UNRELATED',1,'','','Incomplete')"""
            )
            db.execSQL("INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,AutoStatus) VALUES('unrelated-invoice-old','unrelated-invoice-old','P0661','Incomplete')")
            val rows = listOf(
                sale("ABC001", "2", "10"),
                sale("ABC001", "3", "15")
            )
            val result = AndroidSalesImportEngine(it).import(rows, keepMilk = false)
            assertEquals(2, result.acceptedRows)
            db.rawQuery("SELECT AutoStatus FROM PurchaseLines WHERE PurchaseLineKey='old-line'", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Complete", cursor.getString(0))
            }
            db.rawQuery("SELECT ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy FROM PurchaseLineOverrides WHERE PurchaseLineKey='old-line'", null).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Incomplete", cursor.getString(0))
                assertEquals("2027-01-01", cursor.getString(1))
                assertEquals("yesterday", cursor.getString(2))
                assertEquals("operator", cursor.getString(3))
            }
            assertEquals("Incomplete", it.effectivePurchaseLineStatus("old-line"))
            assertEquals("2027-01-01", it.effectivePurchaseLineDueDate("old-line"))
            assertEquals("Complete", it.effectiveFollowUpStatus(invoice))
            assertEquals("2027-01-15", it.effectiveFollowUpDueDate(invoice))
            assertEquals(1, result.insertedRows)
            assertEquals(1, result.duplicateRowsMerged)
            assertEquals(0, result.rejectedRows)
            db.rawQuery(
                "SELECT Quantity,PreNetValue,AverageQuantity,NetValueSum,CalculatedDueDate FROM PurchaseLines WHERE InvoiceKey=?",
                arrayOf(invoice)
            ).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals(5.0, cursor.getDouble(0), 0.0001)
                assertEquals(25.0, cursor.getDouble(1), 0.0001)
                assertEquals(5.0, cursor.getDouble(2), 0.0001)
                assertEquals(25.0, cursor.getDouble(3), 0.0001)
                assertEquals("2027-02-23", cursor.getString(4))
            }
            db.rawQuery(
                "SELECT Action,Notes,ModifiedStatus,ModifiedDueDate,Updated,UpdatedBy FROM FollowUp WHERE FollowUpKey=?",
                arrayOf(invoice)
            ).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Contacted", cursor.getString(0))
                assertEquals("Keep these notes", cursor.getString(1))
                assertEquals("Complete", cursor.getString(2))
                assertEquals("2027-01-15", cursor.getString(3))
                assertEquals("yesterday", cursor.getString(4))
                assertEquals("operator", cursor.getString(5))
            }
        }
    }

    @Test
    fun reimportDoesNotResetPreviouslyCompletedLineWhenAnotherNewerInvoiceIsIncluded() {
        val session = newSession()
        session.use {
            val db = it.database
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC001',NULL,'now')")
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC002',NULL,'now')")
            db.execSQL("INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('MILK01',NULL,'now')")
            val existingKey = RefillRules.purchaseLineKey("MEM-1", "2026-12-01 10:00:00", "P0661", "ABC001")
            val existingInvoice = RefillRules.invoiceKey("MEM-1", "2026-12-01 10:00:00", "P0661")
            db.execSQL(
                """INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Quantity,TrxDate,TrxTime,AutoStatus)
                   VALUES(?,?,?,?,?,'ABC001',1,'2026-12-01','10:00:00','Complete')""",
                arrayOf(existingKey, existingInvoice, "MEM-1", "2026-12-01 10:00:00", "P0661")
            )
            db.execSQL(
                "INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy) VALUES(?,?,?,?,?)",
                arrayOf(existingKey, "Incomplete", "2027-01-20", "before-import", "operator")
            )
            AndroidSalesImportEngine(it).import(
                listOf(
                    sale("ABC001", "1", "5", date = "2026-12-01"),
                    sale("ABC002", "1", "5", date = "2026-12-02")
                ),
                keepMilk = false
            )
            db.rawQuery("SELECT AutoStatus FROM PurchaseLines WHERE PurchaseLineKey=?", arrayOf(existingKey)).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Complete", cursor.getString(0))
            }
            db.rawQuery("SELECT ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy FROM PurchaseLineOverrides WHERE PurchaseLineKey=?", arrayOf(existingKey)).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Incomplete", cursor.getString(0))
                assertEquals("2027-01-20", cursor.getString(1))
                assertEquals("before-import", cursor.getString(2))
                assertEquals("operator", cursor.getString(3))
            }
            assertEquals("Incomplete", it.effectivePurchaseLineStatus(existingKey))
            assertEquals("2027-01-20", it.effectivePurchaseLineDueDate(existingKey))
        }
    }

    @Test
    fun rejectsImportWhenReferenceCodesChangedAfterPreview() {
        val session = newSession()
        session.use {
            val db = it.database
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC001',NULL,'now')")
            db.execSQL("INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('MILK01',NULL,'now')")
            val rows = listOf(sale("ABC001", "1", "5"))
            val engine = AndroidSalesImportEngine(it)
            val preview = engine.preview(rows, keepMilk = false)
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC002',NULL,'changed-after-preview')")
            try {
                engine.import(rows, keepMilk = false, expectedPreview = preview)
                fail("Import must reject reference changes made after preview")
            } catch (expected: IllegalStateException) {
                assertTrue(expected.message.orEmpty().contains("تغيرت قوائم Master"))
            }
            assertEquals(0L, count(db, "PurchaseLines"))
            assertEquals(0L, count(db, "ImportRuns"))
        }
    }

    @Test
    fun rejectsOlderOrSameDateUploadWithoutChangingDatabase() {
        val session = newSession()
        session.use {
            val db = it.database
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC001',NULL,'now')")
            db.execSQL("INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('MILK01',NULL,'now')")
            db.execSQL(
                """INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Quantity,TrxDate,TrxTime)
                   VALUES('old-key','old-invoice','MEM-1','2026-12-02 10:00:00','P0661','ABC001',1,'2026-12-02','10:00:00')"""
            )
            val before = count(db, "PurchaseLines")
            try {
                AndroidSalesImportEngine(it).import(listOf(sale("ABC001", "1", "1", date = "2026-12-02")), false)
                fail("Same-date upload should be rejected")
            } catch (expected: IllegalStateException) {
                assertTrue(expected.message.orEmpty().contains("أحدث تاريخ محفوظ"))
            }
            assertEquals(before, count(db, "PurchaseLines"))
            assertEquals(0L, count(db, "ImportRuns"))
        }
    }

    @Test
    fun rollsBackPurchaseLinesAndImportHistoryWhenInvoiceFollowUpWriteFails() {
        val session = newSession()
        session.use {
            val db = it.database
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC001',NULL,'now')")
            db.execSQL("INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('MILK01',NULL,'now')")
            db.execSQL("""CREATE TRIGGER fail_followup_insert BEFORE INSERT ON FollowUp
                BEGIN SELECT RAISE(ABORT, 'forced follow-up failure'); END;""")
            try {
                AndroidSalesImportEngine(it).import(listOf(sale("ABC001", "1", "5")), false)
                fail("The forced FollowUp failure should abort import")
            } catch (_: android.database.sqlite.SQLiteException) {
                // Expected: the surrounding SQLite transaction must roll back all import writes.
            }
            assertEquals(0L, count(db, "PurchaseLines"))
            assertEquals(0L, count(db, "ImportRuns"))
        }
    }

    @Test
    fun omitsMilkWhenDisabledAndRejectsRowsFromAnotherBranch() {
        val session = newSession()
        session.use {
            val db = it.database
            db.execSQL("INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC001',NULL,'now')")
            db.execSQL("INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('MILK01',NULL,'now')")
            val preview = AndroidSalesImportEngine(it).preview(
                listOf(
                    sale("MILK01", "1", "1"),
                    sale("ABC001", "1", "1", branch = "P0806")
                ),
                keepMilk = false
            )
            assertEquals(0, preview.acceptedRows)
            assertEquals(1, preview.milkRowsOmitted)
            assertEquals(1, preview.rejectedRows)
        }
    }

    private fun newSession(): BranchDatabaseSession {
        val file = File.createTempFile("phase3-import-", ".db")
        val db = SQLiteDatabase.openOrCreateDatabase(file, null)
        db.execSQL("CREATE TABLE BranchSnapshotMetadata(Id INTEGER PRIMARY KEY,Branch TEXT NOT NULL,FormatVersion TEXT NOT NULL)")
        db.execSQL("INSERT INTO BranchSnapshotMetadata VALUES(1,'P0661','1')")
        db.execSQL("CREATE TABLE MasterCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE MilkCodes(Code TEXT PRIMARY KEY,Description TEXT,UpdatedAt TEXT NOT NULL)")
        db.execSQL("CREATE TABLE PurchaseLineOverrides(PurchaseLineKey TEXT PRIMARY KEY,ModifiedStatus TEXT,ModifiedDueDate TEXT,UpdatedAt TEXT,UpdatedBy TEXT)")
        db.execSQL("""CREATE TABLE PurchaseLines(
            PurchaseLineKey TEXT PRIMARY KEY,InvoiceKey TEXT NOT NULL,MembershipId TEXT NOT NULL,FullTrxTime TEXT NOT NULL,
            Branch TEXT NOT NULL,ItemCode TEXT NOT NULL,Description TEXT NOT NULL DEFAULT '',NphiesPayerCode TEXT NOT NULL DEFAULT '',
            Quantity REAL NOT NULL,PreNetValue REAL NOT NULL DEFAULT 0,ReceiptNumber TEXT NOT NULL DEFAULT '',TrxMonth TEXT NOT NULL DEFAULT '',
            TrxDate TEXT NOT NULL DEFAULT '',TrxTime TEXT NOT NULL DEFAULT '',LoyaltyName TEXT NOT NULL DEFAULT '',LoyaltyPhone TEXT NOT NULL DEFAULT '',
            SourceFile TEXT NOT NULL DEFAULT '',IsMilk INTEGER NOT NULL DEFAULT 0,AverageQuantity REAL NOT NULL DEFAULT 0,
            NetValueSum REAL NOT NULL DEFAULT 0,CalculatedDueDate TEXT NOT NULL DEFAULT '',PayloadJson TEXT NOT NULL DEFAULT '{}',
            UpdatedAt TEXT NOT NULL DEFAULT '',AutoStatus TEXT NOT NULL DEFAULT 'Incomplete')""")
        db.execSQL("""CREATE TABLE FollowUp(
            FollowUpKey TEXT PRIMARY KEY,InvoiceKey TEXT NOT NULL DEFAULT '',Branch TEXT NOT NULL DEFAULT '',LoyaltyPhone TEXT NOT NULL DEFAULT '',
            MembershipId TEXT NOT NULL DEFAULT '',TrxDate TEXT NOT NULL DEFAULT '',TrxTime TEXT NOT NULL DEFAULT '',LoyaltyName TEXT NOT NULL DEFAULT '',
            Action TEXT,Notes TEXT,AutoStatus TEXT,ModifiedStatus TEXT,ModifiedDueDate TEXT,Updated TEXT,UpdatedBy TEXT)""")
        db.execSQL("""CREATE TABLE ImportRuns(
            Id INTEGER PRIMARY KEY AUTOINCREMENT,StartedAt TEXT NOT NULL,SourceFiles TEXT NOT NULL,AcceptedRows INTEGER NOT NULL,
            RejectedRows INTEGER NOT NULL,InsertedRows INTEGER NOT NULL DEFAULT 0,UpdatedRows INTEGER NOT NULL DEFAULT 0,
            DuplicateRowsMerged INTEGER NOT NULL DEFAULT 0,MilkRowsOmitted INTEGER NOT NULL DEFAULT 0)""")
        return BranchDatabaseSession(db, file, "P0661")
    }

    private fun sale(code: String, qty: String, net: String, date: String = "2026-12-01", branch: String = "P0661") =
        IncomingSaleRow(
            branch = branch, trxDate = date, trxTime = "10:00:00", itemCode = code,
            quantity = BigDecimal(qty), preNetValue = BigDecimal(net), membershipId = "MEM-1",
            loyaltyPhone = "0500000000", sourceFile = "sales.xlsx"
        )

    private fun count(db: SQLiteDatabase, table: String): Long =
        db.rawQuery("SELECT COUNT(*) FROM $table", null).use { it.moveToFirst(); it.getLong(0) }
}
