package com.insurancerefill.android.data

import android.app.Application
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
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
class BranchDatabaseRepositoryRobolectricTest {
    private val app: Application get() = RuntimeEnvironment.getApplication()

    @Test
    fun createsPrivateWritableCopyAndKeepsSourceSnapshotUnchanged() {
        val source = fixture()
        val sourceHash = sha256(source)
        val repository = BranchDatabaseRepository(app)

        val session = repository.openFromValidatedSnapshot(source, "P0661")
        session.use {
            val before = it.purchaseLineCount()
            it.upsertPurchaseLine(sampleLine())
            assertEquals(before + 1, it.purchaseLineCount())
            assertEquals(1L, it.invoiceLineCount("member-test|2026-12-01 10:00:00|P0661"))
            it.database.execSQL(
                "UPDATE PurchaseLines SET AutoStatus='Complete' WHERE PurchaseLineKey=?",
                arrayOf(sampleLine().purchaseLineKey)
            )
            it.database.execSQL(
                "INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy) VALUES(?,?,?,?,?)",
                arrayOf(sampleLine().purchaseLineKey, "Incomplete", "2027-01-20", "before", "operator")
            )
            it.upsertPurchaseLine(sampleLine(description = "Updated description"))
            assertEquals(before + 1, it.purchaseLineCount())
            it.database.rawQuery(
                "SELECT AutoStatus FROM PurchaseLines WHERE PurchaseLineKey=?",
                arrayOf(sampleLine().purchaseLineKey)
            ).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Complete", cursor.getString(0))
            }
            it.database.rawQuery(
                "SELECT ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy FROM PurchaseLineOverrides WHERE PurchaseLineKey=?",
                arrayOf(sampleLine().purchaseLineKey)
            ).use { cursor ->
                assertTrue(cursor.moveToFirst())
                assertEquals("Incomplete", cursor.getString(0))
                assertEquals("2027-01-20", cursor.getString(1))
                assertEquals("before", cursor.getString(2))
                assertEquals("operator", cursor.getString(3))
            }
            assertTrue(it.databaseFile.canonicalPath.startsWith(app.getDatabasePath("placeholder").parentFile!!.canonicalPath))
        }

        assertEquals(sourceHash, sha256(source))
    }

    @Test
    fun rejectsCrossBranchWritesBeforeDatabaseMutation() {
        val session = BranchDatabaseRepository(app).openFromValidatedSnapshot(fixture(), "P0661")
        session.use {
            val before = it.purchaseLineCount()
            assertThrows(IllegalArgumentException::class.java) {
                it.upsertPurchaseLine(sampleLine(branch = "P0806"))
            }
            assertEquals(before, it.purchaseLineCount())
        }
    }

    @Test
    fun rejectsPurchaseLineKeyThatDoesNotMatchDesktopIdentity() {
        val session = BranchDatabaseRepository(app).openFromValidatedSnapshot(fixture(), "P0661")
        session.use {
            val error = assertThrows(IllegalArgumentException::class.java) {
                it.upsertPurchaseLine(sampleLine().copy(purchaseLineKey = "wrong-key"))
            }
            assertTrue(error.message.orEmpty().contains("identity rule"))
        }
    }

    @Test
    fun refusesToReplaceAnExistingLocalBranchDatabase() {
        val source = fixture()
        val repository = BranchDatabaseRepository(app)
        repository.openFromValidatedSnapshot(source, "P0661").close()

        val error = assertThrows(IllegalStateException::class.java) {
            repository.openFromValidatedSnapshot(source, "P0661")
        }
        assertTrue(error.message.orEmpty().contains("Refusing to overwrite"))
    }

    @Test
    fun reopensExistingLocalBranchDatabaseAfterSnapshotBootstrap() {
        val source = fixture()
        val repository = BranchDatabaseRepository(app)
        val initialCount = repository.openFromValidatedSnapshot(source, "P0661").use {
            it.purchaseLineCount()
        }
        assertTrue(repository.hasLocalDatabase("P0661"))
        repository.openExistingBranchDatabase("P0661").use { session ->
            assertEquals("P0661", session.branch)
            assertEquals(initialCount, session.purchaseLineCount())
        }
    }

    @Test
    fun refusesToBootstrapOverOrphanWalOrShmSidecars() {
        val database = app.getDatabasePath("insurance_refill_branch_p0661.db")
        val wal = File(database.absolutePath + "-wal")
        wal.parentFile?.mkdirs()
        wal.writeText("orphan wal")
        val repository = BranchDatabaseRepository(app)
        assertTrue(repository.hasLocalDatabase("P0661"))
        val error = assertThrows(IllegalStateException::class.java) {
            repository.openFromValidatedSnapshot(fixture(), "P0661")
        }
        assertTrue(error.message.orEmpty().contains("SQLite sidecar"))
        assertTrue(wal.exists())
        assertFalse(database.exists())
    }

    @Test
    fun rejectsSnapshotForDifferentBranchWithoutCreatingLocalDatabase() {
        val source = fixture()
        val error = assertThrows(IllegalStateException::class.java) {
            BranchDatabaseRepository(app).openFromValidatedSnapshot(source, "P0806")
        }
        assertTrue(error.message.orEmpty().contains("Snapshot rejected"))
        assertFalse(app.getDatabasePath("insurance_refill_branch_p0806.db").exists())
    }

    private fun fixture(): File {
        val input = requireNotNull(javaClass.classLoader?.getResourceAsStream("desktop-2.0.8-p0661.db"))
        val file = File.createTempFile("desktop-208-phase3-", ".db", app.cacheDir)
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }
        return file
    }

    private fun sampleLine(
        branch: String = "P0661",
        description: String = "Phase 3 repository test row"
    ) = PurchaseLineRecord(
        purchaseLineKey = "member-test|2026-12-01 10:00:00|P0661|ITEM-PHASE3",
        invoiceKey = "member-test|2026-12-01 10:00:00|P0661",
        membershipId = "member-test",
        fullTrxTime = "2026-12-01 10:00:00",
        branch = branch,
        itemCode = "item-phase3",
        description = description,
        quantity = 1.0,
        trxDate = "2026-12-01",
        trxTime = "10:00:00",
        updatedAt = "2026-12-05T00:00:00Z"
    )

    private fun sha256(file: File): String =
        MessageDigest.getInstance("SHA-256")
            .digest(file.readBytes())
            .joinToString("") { "%02x".format(it) }
}
