package com.insurancerefill.android.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PortableSchemaContractTest {
    @Test
    fun desktopBaselineIsExplicitlyPinned() {
        assertEquals("2.0.7", PortableSchemaContract.DESKTOP_VERSION)
        assertEquals("1", PortableSchemaContract.SNAPSHOT_FORMAT_VERSION)
        assertEquals("1.0.0", PortableSchemaContract.BUSINESS_RULE_CONTRACT_VERSION)
        assertEquals(0, PortableSchemaContract.LEGACY_SQLITE_USER_VERSION)
    }

    @Test
    fun requiredTablesCoverOperationalBranchData() {
        val names = PortableSchemaContract.requiredTables.map { it.name }.toSet()
        assertEquals(setOf(
            "Users", "MasterCodes", "MilkCodes", "PurchaseLines", "PurchaseLineOverrides",
            "ImportRuns", "MasterRefreshRuns", "MilkRefreshRuns", "FollowUp",
            "LegacyFollowUpRows", "LegacyMigrationRuns", "SavedPrescriptions",
            "SavedPrescriptionLines", "CentralReferenceState", "BranchDriveBackupState",
            "BranchCloudSnapshotState", "BranchSnapshotMetadata"
        ), names)
        assertEquals(setOf("MedicalDocuments", "MedicalDocumentSyncQueue"), PortableSchemaContract.optionalPairedTables)
    }

    @Test
    fun noUnreviewedAutomaticMigrationsAreRegistered() {
        assertTrue(PortableSchemaContract.migrations.isEmpty())
    }

    @Test
    fun migrationMustAdvanceExactlyOneVersion() {
        val valid = SchemaMigration(0, 1, "Initial reviewed migration")
        assertEquals(1, valid.toVersion)
        var rejected = false
        try {
            SchemaMigration(0, 2, "Skipped a version")
        } catch (_: IllegalArgumentException) {
            rejected = true
        }
        assertTrue(rejected)
    }

    @Test
    fun readOnlyInspectionNeverGrantsWritePermission() {
        val result = SnapshotInspectionResult(
            SnapshotCompatibility.COMPATIBLE_READ_ONLY,
            "Validated"
        )
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
    }
}
