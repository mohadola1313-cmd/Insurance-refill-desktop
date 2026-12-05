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
        assertEquals("Inspector result: ${result.compatibility}; ${result.message}; tables=${result.tablesFound}", SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
        assertEquals(before, sha256(file))
    }

    @Test
    fun acceptsSnapshotGeneratedByDesktop207Services() {
        val file = copyClasspathFixture("desktop-2.0.7-p0661.db")
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Desktop fixture rejected: ${result.compatibility}; ${result.message}", SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
    }

    @Test
    fun rejectsDesktopGeneratedSnapshotContainingCrossBranchMedicalDocuments() {
        val file = copyClasspathFixture("desktop-2.0.7-medical-leak.db")
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("MedicalDocuments"))
    }

    @Test
    fun rejectsSnapshotForDifferentBranch() {
        val file = createSnapshot(metadataBranch = "P0806")
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertFalse(result.canRead)
    }

    @Test
    fun rejectsPurchaseRowsFromAnotherBranch() {
        val file = createSnapshot(includeForeignPurchaseLine = true)
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("PurchaseLines"))
    }

    @Test
    fun rejectsUserRowsInsideBranchSnapshot() {
        val file = createSnapshot(includeUser = true)
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("user records"))
    }

    @Test
    fun rejectsOrphanPurchaseLineOverride() {
        val file = createSnapshot(includeOrphanOverride = true)
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("orphan purchase-line overrides"))
    }

    @Test
    fun rejectsOrphanSavedPrescriptionLine() {
        val file = createSnapshot(includeOrphanPrescriptionLine = true)
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertTrue(result.message.contains("orphan saved-prescription lines"))
    }

    @Test
    fun rejectsPartialMedicalDocumentSchema() {
        val file = createSnapshot(includeOnlyMedicalDocumentsTable = true)
        val result = DesktopSnapshotInspector().inspect(file, branch)
        assertEquals("Unexpected compatibility: ${result.compatibility}; ${result.message}", SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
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

    private fun copyClasspathFixture(name: String): File {
        val stream = requireNotNull(javaClass.classLoader?.getResourceAsStream(name)) {
            "Desktop-generated SQLite fixture $name is missing from the JVM test classpath."
        }
        val file = File(RuntimeEnvironment.getApplication().cacheDir, "fixture-${System.nanoTime()}.db")
        stream.use { input -> file.outputStream().use { output -> input.copyTo(output) } }
        return file
    }

    private fun createSnapshot(
        metadataBranch: String = branch,
        includeForeignPurchaseLine: Boolean = false,
        includeUser: Boolean = false,
        includeOrphanOverride: Boolean = false,
        includeOrphanPrescriptionLine: Boolean = false,
        includeOnlyMedicalDocumentsTable: Boolean = false
    ): File {
        val file = File(RuntimeEnvironment.getApplication().cacheDir, "snapshot-${System.nanoTime()}.db")
        val db = SQLiteDatabase.openOrCreateDatabase(file.absolutePath, null)
        try {
            createContractTables(db)
            db.execSQL("PRAGMA user_version=0")
            db.execSQL("INSERT INTO BranchSnapshotMetadata(Id, Branch, FormatVersion) VALUES(1, ?, '1')", arrayOf(metadataBranch))
            val rowBranch = if (includeForeignPurchaseLine) "P0806" else branch
            db.execSQL("INSERT INTO PurchaseLines(PurchaseLineKey, InvoiceKey, MembershipId, FullTrxTime, Branch, ItemCode, Quantity, CalculatedDueDate, AutoStatus) VALUES('line-1','invoice-1','member-1','2026-01-01T10:00:00',?,'ITEM-1',1,'2026-01-29','Incomplete')", arrayOf(rowBranch))
            db.execSQL("INSERT INTO FollowUp(FollowUpKey, InvoiceKey, Branch, Action, Notes, AutoStatus, ModifiedStatus, ModifiedDueDate) VALUES('follow-1','invoice-1',?,'Not contacted','','Incomplete',NULL,NULL)", arrayOf(branch))
            db.execSQL("INSERT INTO LegacyFollowUpRows(LegacyRowKey, Branch, MembershipId) VALUES('legacy-1',?,'member-1')", arrayOf(branch))
            db.execSQL("INSERT INTO SavedPrescriptions(Id, InvoiceKey, MembershipId, Branch) VALUES('rx-1','invoice-1','member-1',?)", arrayOf(branch))
            db.execSQL("INSERT INTO SavedPrescriptionLines(Id, PrescriptionId, ItemCode, Quantity) VALUES(1,'rx-1','ITEM-1',1)")
            if (includeUser) db.execSQL("INSERT INTO Users(UserId, Role, Approval, Branch) VALUES('test-user','User','Approved',?)", arrayOf(branch))
            if (includeOrphanOverride) db.execSQL("INSERT INTO PurchaseLineOverrides(PurchaseLineKey, ModifiedStatus, ModifiedDueDate) VALUES('missing-line','Complete',NULL)")
            if (includeOrphanPrescriptionLine) db.execSQL("INSERT INTO SavedPrescriptionLines(Id, PrescriptionId, ItemCode, Quantity) VALUES(2,'missing-rx','ITEM-2',1)")
            if (includeOnlyMedicalDocumentsTable) db.execSQL("CREATE TABLE MedicalDocuments(DocumentID TEXT, Branch TEXT)")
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
            "ImportRuns" to "Id",
            "MasterRefreshRuns" to "Id",
            "MilkRefreshRuns" to "Id",
            "FollowUp" to "FollowUpKey",
            "LegacyFollowUpRows" to "LegacyRowKey",
            "LegacyMigrationRuns" to "Id",
            "SavedPrescriptions" to "Id",
            "SavedPrescriptionLines" to "Id",
            "CentralReferenceState" to "Id",
            "BranchDriveBackupState" to "Branch",
            "BranchCloudSnapshotState" to "Branch",
            "BranchSnapshotMetadata" to "Id"
        )
        val integerPrimaryKeyTables = setOf(
            "ImportRuns", "MasterRefreshRuns", "MilkRefreshRuns",
            "LegacyMigrationRuns", "SavedPrescriptionLines",
            "CentralReferenceState", "BranchSnapshotMetadata"
        )
        for (contract in PortableSchemaContract.requiredTables) {
            val primaryKey = primaryKeys.getValue(contract.name)
            val definitions = contract.requiredColumns.sorted().map { column ->
                val type = if (column == "SourceRowNumber" ||
                    (column == "Id" && contract.name in integerPrimaryKeyTables)
                ) "INTEGER" else "TEXT"
                if (column == primaryKey) "$column $type PRIMARY KEY" else "$column $type"
            }
            db.execSQL("CREATE TABLE ${contract.name}(${definitions.joinToString(",")})")
        }
    }

    private fun sha256(file: File): String =
        MessageDigest.getInstance("SHA-256").digest(file.readBytes()).joinToString("") { "%02x".format(it) }
}
