package com.insurancerefill.android.data

import android.app.Application
import java.io.File
import java.security.MessageDigest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class BranchSnapshotPackageBuilderRobolectricTest {
    private val app: Application get() = RuntimeEnvironment.getApplication()

    @Test
    fun checkpointsClosesAndBuildsVerifiedDesktopCompatiblePackage() {
        val repository = BranchDatabaseRepository(app)
        val session = repository.openFromValidatedSnapshot(fixture(), "P0661")
        val built = BranchSnapshotPackageBuilder().build(session, File(app.cacheDir, "snapshot-builder-test"))
        try {
            assertTrue(built.packageFile.isFile)
            assertTrue(built.sizeBytes in 1..(10L * 1024 * 1024))
            assertEquals(built.sizeBytes, built.packageFile.length())
            assertEquals(sha256(built.packageFile), built.sha256)
            val prepared = SnapshotPackageReader().prepare(built.packageFile, app.cacheDir)
            assertEquals(prepared.databaseSha256, built.databaseSha256)
            assertTrue(built.databaseSha256.matches(Regex("[a-f0-9]{64}")))
            assertTrue(built.sha256.matches(Regex("[a-f0-9]{64}")))
            assertTrue(built.databaseSha256 != built.sha256)
            assertTrue(DesktopSnapshotInspector().inspect(prepared.file, "P0661").canRead)
            assertTrue(repository.hasLocalDatabase("P0661"))
            repository.openExistingBranchDatabase("P0661").use {
                assertEquals("P0661", it.branch)
                assertTrue(it.purchaseLineCount() > 0)
            }
        } finally {
            built.packageFile.delete()
        }
    }

    @Test
    fun validatedCloudReplacementRetainsRecoveryCopy() {
        val repository = BranchDatabaseRepository(app)
        repository.openFromValidatedSnapshot(fixture(), "P0661").close()
        val recovery = File(app.filesDir, "recovery-test")
        val backup = repository.replaceFromValidatedSnapshot(fixture(), "P0661", recovery)
        assertTrue(backup.isFile)
        assertTrue(backup.length() > 0)
        repository.openExistingBranchDatabase("P0661").use {
            assertEquals("P0661", it.branch)
            assertTrue(it.purchaseLineCount() > 0)
        }
    }

    @Test
    fun explicitCloudRestoreRetainsWalSidecarBeforeReplacement() {
        val repository = BranchDatabaseRepository(app)
        repository.openFromValidatedSnapshot(fixture(), "P0661").close()
        val database = app.getDatabasePath("insurance_refill_branch_p0661.db")
        val wal = File(database.absolutePath + "-wal")
        wal.writeText("synthetic WAL recovery payload")

        val backup = repository.replaceFromValidatedSnapshot(fixture(), "P0661", File(app.filesDir, "wal-recovery-test"))
        val walBackup = File(backup.parentFile, backup.name.removeSuffix(".db") + ".wal")
        assertTrue(backup.isFile)
        assertTrue(walBackup.isFile)
        assertTrue(walBackup.readText().contains("synthetic WAL"))
        assertTrue(!wal.exists())
        repository.openExistingBranchDatabase("P0661").use {
            assertEquals("P0661", it.branch)
            assertTrue(it.purchaseLineCount() > 0)
        }
    }

    private fun fixture(): File {
        val input = requireNotNull(javaClass.classLoader?.getResourceAsStream("desktop-2.0.8-p0661.db"))
        val file = File.createTempFile("desktop-208-cloud-package-test-", ".db", app.cacheDir)
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }
        return file
    }

    private fun sha256(file: File): String =
        MessageDigest.getInstance("SHA-256").digest(file.readBytes())
            .joinToString("") { "%02x".format(it) }
}
