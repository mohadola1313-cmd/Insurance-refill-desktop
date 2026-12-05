package com.insurancerefill.android.data

import android.database.sqlite.SQLiteDatabase
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import java.io.File
import java.security.MessageDigest

@RunWith(AndroidJUnit4::class)
class DesktopSnapshotInspectorTest {
    private val branch = "P0661"
    private val context get() = InstrumentationRegistry.getInstrumentation().targetContext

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
        val file = File(context.cacheDir, "corrupt-${System.nanoTime()}.db")
        file.writeBytes("not a sqlite database".toByteArray())

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertFalse(result.canRead)
    }

    @Test
    fun acceptsSnapshotGeneratedByDesktopCloudSnapshotService() {
        val input = requireNotNull(InstrumentationRegistry.getInstrumentation().context.assets.open("desktop-2.0.8-p0661.db")) { "Desktop-generated clean fixture is missing from the test classpath." }
        val file = File(context.cacheDir, "desktop-generated-${System.nanoTime()}.db")
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }

        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
    }

    @Test
    fun acceptsDesktopGeneratedSnapshotWithBranchScopedMedicalDocumentsReadOnly() {
        val input = InstrumentationRegistry.getInstrumentation().context.assets.open("desktop-2.0.8-medical-clean.db")
        val file = File(context.cacheDir, "desktop-medical-clean-${System.nanoTime()}.db")
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }

        val before = sha256(file)
        val result = DesktopSnapshotInspector().inspect(file, branch)

        assertEquals(SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
        assertEquals(before, sha256(file))
    }

    @Test
    fun rejectsDesktopGeneratedSnapshotWithCrossBranchMedicalDocuments() {
        val input = requireNotNull(InstrumentationRegistry.getInstrumentation().context.assets.open("desktop-2.0.8-medical-leak.db")) { "Desktop-generated medical-leak fixture is missing from the test classpath." }
        val file = File(context.cacheDir, "desktop-medical-leak-${System.nanoTime()}.db")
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
        val file = File(context.cacheDir, "snapshot-${System.nanoTime()}.db")
        val db = SQLiteDatabase.openOrCreateDatabase(file.absolutePath, null)
        try {
            createContractTables(db)
            if (includeCrossBranchMetadata) {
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

    private fun createContractTables(db: SQLiteDatabase) {
        val primaryKeys = mapOf(
            "Users" to "UserId",
            "MasterCodes" to "Code",
            "MilkCodes" to "Code",
            "PurchaseLines" to "PurchaseLineKey",
            "PurchaseLineOverrides" to "PurchaseLineKey",
            "FollowUp" to "FollowUpKey",
            "LegacyFollowUpRows" to "LegacyRowKey",
            "SavedPrescriptions" to "Id",
            "SavedPrescriptionLines" to "Id",
            "BranchDriveBackupState" to "Branch",
            "BranchCloudSnapshotState" to "Branch",
            "BranchSnapshotMetadata" to "Id"
        )
        for (contract in PortableSchemaContract.requiredTables) {
            val primaryKey = primaryKeys[contract.name]
            val definitions = contract.requiredColumns.sorted().map { column ->
                if (column == primaryKey) "$column TEXT PRIMARY KEY" else "$column TEXT"
            }
            db.execSQL("CREATE TABLE ${contract.name}(${definitions.joinToString(",")})")
        }
    }

    private fun sha256(file: File): String =
        MessageDigest.getInstance("SHA-256").digest(file.readBytes()).joinToString("") { "%02x".format(it) }
}
