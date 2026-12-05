package com.insurancerefill.android.data

/**
 * Portable schema contract for Windows Desktop 2.0.8 branch snapshots. The 2.0.8 restore-collision fix changes restore behavior only; the portable SQLite schema and business-rule contract remain unchanged from 2.0.7.
 *
 * Desktop 2.0.8 leaves SQLite PRAGMA user_version at 0. Android therefore
 * verifies the complete structural contract and snapshot metadata instead
 * of inferring compatibility from user_version alone.
 */
object PortableSchemaContract {
    const val DESKTOP_VERSION = "2.0.8"
    const val SNAPSHOT_FORMAT_VERSION = "1"
    const val BUSINESS_RULE_CONTRACT_VERSION = "1.0.0"
    const val LEGACY_SQLITE_USER_VERSION = 0
    // Reserved for a future reviewed Android write schema; not accepted by the inspector yet.
    const val RESERVED_NEXT_ANDROID_SCHEMA_VERSION = 1

    data class TableContract(val name: String, val requiredColumns: Set<String>)

    // Kept in sync with Database.InitializeAsync in Desktop 2.0.8.
    // These are the canonical table and column names, not a guessed Android schema.
    val requiredTables = listOf(
        TableContract("Users", setOf(
            "UserId", "PasswordHash", "PasswordSalt", "Role", "Approval",
            "Branch", "Contact", "CreatedAt", "UpdatedAt"
        )),
        TableContract("MasterCodes", setOf("Code", "Description", "UpdatedAt")),
        TableContract("MilkCodes", setOf("Code", "Description", "UpdatedAt")),
        TableContract("PurchaseLines", setOf(
            "PurchaseLineKey", "InvoiceKey", "MembershipId", "FullTrxTime", "Branch",
            "ItemCode", "Description", "NphiesPayerCode", "Quantity", "PreNetValue",
            "ReceiptNumber", "TrxMonth", "TrxDate", "TrxTime", "LoyaltyName",
            "LoyaltyPhone", "SourceFile", "IsMilk", "AverageQuantity", "NetValueSum",
            "CalculatedDueDate", "PayloadJson", "UpdatedAt", "AutoStatus"
        )),
        TableContract("PurchaseLineOverrides", setOf(
            "PurchaseLineKey", "ModifiedStatus", "ModifiedDueDate", "UpdatedAt", "UpdatedBy"
        )),
        TableContract("ImportRuns", setOf(
            "Id", "StartedAt", "SourceFiles", "AcceptedRows", "RejectedRows",
            "InsertedRows", "UpdatedRows", "DuplicateRowsMerged", "MilkRowsOmitted"
        )),
        TableContract("MasterRefreshRuns", setOf(
            "Id", "RefreshedAt", "SourceFile", "AddedCount", "RemovedCount", "TotalCodes"
        )),
        TableContract("MilkRefreshRuns", setOf(
            "Id", "RefreshedAt", "SourceFile", "TotalCodes"
        )),
        TableContract("FollowUp", setOf(
            "FollowUpKey", "InvoiceKey", "Branch", "LoyaltyPhone", "MembershipId",
            "TrxDate", "TrxTime", "LoyaltyName", "Action", "Notes", "AutoStatus",
            "ModifiedStatus", "ModifiedDueDate", "Updated", "UpdatedBy"
        )),
        TableContract("LegacyFollowUpRows", setOf(
            "LegacyRowKey", "SourceFile", "SourceRowNumber", "Branch", "LoyaltyPhone",
            "DueDate", "TrxDate", "TrxTime", "LoyaltyName", "MembershipId", "Action",
            "Notes", "Updated", "UpdatedBy", "OriginalStatus", "StatusUpdated",
            "ModifiedDueDate", "ModifiedDate", "ItemCode", "ImportedAt", "Matched", "MatchReason"
        )),
        TableContract("LegacyMigrationRuns", setOf(
            "Id", "ImportedAt", "SourceFile", "TotalRows", "MatchedRows", "UnmatchedRows"
        )),
        TableContract("SavedPrescriptions", setOf(
            "Id", "InvoiceKey", "MembershipId", "Branch", "LoyaltyPhone",
            "LoyaltyName", "DueDate", "CreatedAt", "CreatedBy"
        )),
        TableContract("SavedPrescriptionLines", setOf(
            "Id", "PrescriptionId", "ItemCode", "Description", "Quantity", "PreNetValue"
        )),
        TableContract("CentralReferenceState", setOf("Id", "Version", "PublishedAt")),
        TableContract("BranchDriveBackupState", setOf(
            "Branch", "GoogleEmail", "DriveFolderId", "LastSuccessfulBackupUtc",
            "LastSha256", "LastDriveFileId", "UpdatedAt"
        )),
        TableContract("BranchCloudSnapshotState", setOf(
            "Branch", "BaseCloudVersion", "LastLocalHash", "UpdatedAt"
        )),
        TableContract("BranchSnapshotMetadata", setOf("Id", "Branch", "FormatVersion"))
    )

    // MedicalDocuments and MedicalDocumentSyncQueue are created lazily by
    // MedicalDocumentsService.InitializeAsync and must either both exist or both be absent.
    val optionalPairedTables = setOf("MedicalDocuments", "MedicalDocumentSyncQueue")

    /** Only explicit, reviewed migrations may be registered here. */
    val migrations: List<SchemaMigration> = emptyList()
}

data class SchemaMigration(
    val fromVersion: Int,
    val toVersion: Int,
    val description: String
) {
    init {
        require(fromVersion >= 0) { "Migration source version cannot be negative." }
        require(toVersion == fromVersion + 1) { "Migrations must advance exactly one schema version." }
        require(description.isNotBlank()) { "Migration description is required." }
    }
}
