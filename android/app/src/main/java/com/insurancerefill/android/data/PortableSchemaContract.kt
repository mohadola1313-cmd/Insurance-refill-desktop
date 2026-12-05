package com.insurancerefill.android.data

/**
 * Portable schema contract for Windows Desktop 2.0.7 branch snapshots.
 *
 * Desktop 2.0.7 currently leaves SQLite PRAGMA user_version at 0. Therefore
 * Android must not infer compatibility from user_version alone: the legacy
 * format is identified by BranchSnapshotMetadata.FormatVersion = "1" and
 * verified by the required table/column contract.
 */
object PortableSchemaContract {
    const val DESKTOP_VERSION = "2.0.7"
    const val SNAPSHOT_FORMAT_VERSION = "1"
    const val BUSINESS_RULE_CONTRACT_VERSION = "1.0.0"
    const val LEGACY_SQLITE_USER_VERSION = 0
    const val CURRENT_ANDROID_SCHEMA_VERSION = 1

    data class TableContract(val name: String, val requiredColumns: Set<String>)

    val requiredTables = listOf(
        TableContract("Users", setOf("UserId", "Role", "Approval", "Branch")),
        TableContract("PurchaseLines", setOf(
            "PurchaseLineKey", "InvoiceKey", "MembershipId", "FullTrxTime",
            "Branch", "ItemCode", "Quantity", "CalculatedDueDate", "AutoStatus"
        )),
        TableContract("PurchaseLineOverrides", setOf(
            "PurchaseLineKey", "ModifiedStatus", "ModifiedDueDate"
        )),
        TableContract("FollowUp", setOf(
            "FollowUpKey", "InvoiceKey", "Branch", "Action", "Notes",
            "AutoStatus", "ModifiedStatus", "ModifiedDueDate"
        )),
        TableContract("LegacyFollowUpRows", setOf("LegacyRowKey", "Branch", "MembershipId")),
        TableContract("SavedPrescriptions", setOf("Id", "InvoiceKey", "MembershipId", "Branch")),
        TableContract("SavedPrescriptionLines", setOf("PrescriptionId", "ItemCode", "Quantity")),
        TableContract("BranchSnapshotMetadata", setOf("Id", "Branch", "FormatVersion"))
    )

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
