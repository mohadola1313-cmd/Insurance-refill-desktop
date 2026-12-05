package com.insurancerefill.android.data

import android.database.sqlite.SQLiteDatabase
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config
import java.io.File
import java.security.MessageDigest

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class DesktopSnapshotInspectorTest {
    private val branch = "P0661"

    @Test
    fun acceptsDesktopSchemaSnapshotReadOnlyAndDoesNotChangeFile() {
        val file = createSnapshot()
        val before = sha256(file)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
        assertEquals(before, sha256(file))
    }

    @Test
    fun rejectsSnapshotForDifferentBranch() {
        val file = createSnapshot(metadataBranch = "P0806")

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertFalse(result.canRead)
    }

    @Test
    fun rejectsPurchaseRowsFromAnotherBranch() {
        val file = createSnapshot(includeForeignPurchaseLine = true)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("PurchaseLines"))
    }

    @Test
    fun rejectsUserRowsInsideBranchSnapshot() {
        val file = createSnapshot(includeUser = true)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("user records"))
    }

    @Test
    fun rejectsOrphanPurchaseLineOverride() {
        val file = createSnapshot(includeOrphanOverride = true)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("orphan purchase-line overrides"))
    }

    @Test
    fun rejectsOrphanSavedPrescriptionLine() {
        val file = createSnapshot(includeOrphanPrescriptionLine = true)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("orphan saved-prescription lines"))
    }

    @Test
    fun rejectsCrossBranchSnapshotStateMetadata() {
        val file = createSnapshot(includeCrossBranchMetadata = true)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("BranchCloudSnapshotState"))
    }

    @Test
    fun rejectsPartialMedicalDocumentSchema() {
        val file = createSnapshot(includeOnlyMedicalDocumentsTable = true)

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("Medical document tables are incomplete"))
    }

    @Test
    fun rejectsCorruptOrNonSqliteFile() {
        val file = File(RuntimeEnvironment.getApplication().cacheDir, "corrupt-${System.nanoTime()}.db")
        file.writeBytes("not a sqlite database".toByteArray())

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertFalse(result.canRead)
    }

    @Test
    fun acceptsSnapshotGeneratedByDesktopCloudSnapshotService() {
        val input = requireNotNull(javaClass.getResourceAsStream("/desktop-2.0.7-p0661.db")) { "Desktop-generated clean fixture is missing from the test classpath." }
        val file = File(RuntimeEnvironment.getApplication().cacheDir, "desktop-generated-${System.nanoTime()}.db")
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
    }

    @Test
    fun rejectsDesktopGeneratedSnapshotWithCrossBranchMedicalDocuments() {
        val input = requireNotNull(javaClass.getResourceAsStream("/desktop-2.0.7-medical-leak.db")) { "Desktop-generated medical-leak fixture is missing from the test classpath." }
        val file = File(RuntimeEnvironment.getApplication().cacheDir, "desktop-medical-leak-${System.nanoTime()}.db")
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("MedicalDocuments"))
    }

    private fun createSnapshot(
        metadataBranch: String = branch,
        includeForeignPurchaseLine: Boolean = false,
        includeUser: Boolean = false,
        includeOrphanOverride: Boolean = false,
        includeOrphanPrescriptionLine: Boolean = false,
        includeOnlyMedicalDocumentsTable: Boolean = false,
        includeCrossBranchMetadata: Boolean = false
    ): File {
        val file = File(RuntimeEnvironment.getApplication().cacheDir, "snapshot-${System.nanoTime()}.db")
        val db = SQLiteDatabase.openOrCreateDatabase(file, null)
        try {
            db.execSQL("CREATE TABLE Users(UserId TEXT PRIMARY KEY, Role TEXT, Approval TEXT, Branch TEXT)")
            db.execSQL("""CREATE TABLE PurchaseLines(
                PurchaseLineKey TEXT PRIMARY KEY, InvoiceKey TEXT, MembershipId TEXT, FullTrxTime TEXT,
                Branch TEXT, ItemCode TEXT, Quantity REAL, CalculatedDueDate TEXT, AutoStatus TEXT)""")
            db.execSQL("CREATE TABLE PurchaseLineOverrides(PurchaseLineKey TEXT PRIMARY KEY, ModifiedStatus TEXT, ModifiedDueDate TEXT)")
            db.execSQL("""CREATE TABLE FollowUp(
                FollowUpKey TEXT PRIMARY KEY, InvoiceKey TEXT, Branch TEXT, Action TEXT, Notes TEXT,
                AutoStatus TEXT, ModifiedStatus TEXT, ModifiedDueDate TEXT)""")
            db.execSQL("CREATE TABLE LegacyFollowUpRows(LegacyRowKey TEXT PRIMARY KEY, Branch TEXT, MembershipId TEXT)")
            db.execSQL("CREATE TABLE SavedPrescriptions(Id TEXT PRIMARY KEY, InvoiceKey TEXT, MembershipId TEXT, Branch TEXT)")
            db.execSQL("CREATE TABLE SavedPrescriptionLines(Id INTEGER PRIMARY KEY, PrescriptionId TEXT, ItemCode TEXT, Quantity REAL)")
            db.execSQL("CREATE TABLE BranchSnapshotMetadata(Id INTEGER PRIMARY KEY CHECK(Id=1), Branch TEXT, FormatVersion TEXT)")
            if (includeCrossBranchMetadata) {
                db.execSQL("CREATE TABLE BranchCloudSnapshotState(Branch TEXT PRIMARY KEY, BaseCloudVersion TEXT, LastLocalHash TEXT, UpdatedAt TEXT)")
                db.execSQL("INSERT INTO BranchCloudSnapshotState(Branch, BaseCloudVersion, LastLocalHash, UpdatedAt) VALUES('P0806','v1','hash','2026-12-01')")
            }
            db.execSQL("PRAGMA user_version=0")
            db.execSQL("INSERT INTO BranchSnapshotMetadata(Id, Branch, FormatVersion) VALUES(1, ?, '1')", arrayOf(metadataBranch))
            db.execSQL(
                "INSERT INTO PurchaseLines(PurchaseLineKey, InvoiceKey, MembershipId, FullTrxTime, Branch, ItemCode, Quantity, CalculatedDueDate, AutoStatus) VALUES('line-1','invoice-1','member-1','2026-01-01T10:00:00','${if (includeForeignPurchaseLine) "P0806" else branch}','ITEM-1',1,'2026-01-29','Incomplete')"
            )
            db.execSQL("INSERT INTO FollowUp(FollowUpKey, InvoiceKey, Branch, Action, Notes, AutoStatus, ModifiedStatus, ModifiedDueDate) VALUES('follow-1','invoice-1',?,'Not contacted','','Incomplete',NULL,NULL)", arrayOf(branch))
            db.execSQL("INSERT INTO LegacyFollowUpRows(LegacyRowKey, Branch, MembershipId) VALUES('legacy-1',?,'member-1')", arrayOf(branch))
            db.execSQL("INSERT INTO SavedPrescriptions(Id, InvoiceKey, MembershipId, Branch) VALUES('rx-1','invoice-1','member-1',?)", arrayOf(branch))
            db.execSQL("INSERT INTO SavedPrescriptionLines(PrescriptionId, ItemCode, Quantity) VALUES('rx-1','ITEM-1',1)")
            if (includeUser) {
                db.execSQL("INSERT INTO Users(UserId, Role, Approval, Branch) VALUES('test-user','User','Approved',?)", arrayOf(branch))
            }
            if (includeOrphanOverride) {
                db.execSQL("INSERT INTO PurchaseLineOverrides(PurchaseLineKey, ModifiedStatus, ModifiedDueDate) VALUES('missing-line','Complete',NULL)")
            }
            if (includeOrphanPrescriptionLine) {
                db.execSQL("INSERT INTO SavedPrescriptionLines(PrescriptionId, ItemCode, Quantity) VALUES('missing-rx','ITEM-2',1)")
            }
            if (includeOnlyMedicalDocumentsTable) {
                db.execSQL("CREATE TABLE MedicalDocuments(DocumentID TEXT, Branch TEXT)")
            }
        } finally {
            db.close()
        }
        return file
    }

    private fun sha256(file: File): String =
        MessageDigest.getInstance("SHA-256").digest(file.readBytes()).joinToString("") { "%02x".format(it) }
}
