package com.insurancerefill.android.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import android.database.sqlite.SQLiteDatabase
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class DesktopSnapshotInspectorRobolectricTest {
    @Test
    fun acceptsSnapshotGeneratedByDesktop207ServicesReadOnly() {
        val file = copyFixture("desktop-2.0.7-p0661.db")
        val before = sha256(file)

        val result = DesktopSnapshotInspector().inspect(file, "P0661")

        assertEquals(SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
        assertEquals(before, sha256(file))
    }

    @Test
    fun acceptsDesktopGeneratedSnapshotWithBranchScopedMedicalDocumentsReadOnly() {
        val file = copyFixture("desktop-2.0.7-medical-clean.db")
        val before = sha256(file)

        val result = DesktopSnapshotInspector().inspect(file, "P0661")

        assertEquals(SnapshotCompatibility.COMPATIBLE_READ_ONLY, result.compatibility)
        assertTrue(result.canRead)
        assertFalse(result.canWrite)
        assertEquals(before, sha256(file))
    }

    @Test
    fun rejectsTamperedDesktopSnapshotContainingAnotherBranchesMedicalDocument() {
        val file = copyFixture("desktop-2.0.7-medical-leak.db")

        val result = DesktopSnapshotInspector().inspect(file, "P0661")

        assertEquals(SnapshotCompatibility.INVALID_OR_UNSAFE, result.compatibility)
        assertFalse(result.canRead)
        assertTrue(result.message.contains("MedicalDocuments"))
    }


    @Test
    fun rejectsUnreviewedNonZeroSqliteUserVersion() {
        val file = copyFixture("desktop-2.0.7-p0661.db")
        val writable = SQLiteDatabase.openDatabase(
            file.absolutePath,
            null,
            SQLiteDatabase.OPEN_READWRITE
        )
        writable.use { it.execSQL("PRAGMA user_version=1") }

        val result = DesktopSnapshotInspector().inspect(file, "P0661")

        assertEquals(SnapshotCompatibility.INCOMPATIBLE, result.compatibility)
        assertTrue(result.message.contains("user_version"))
    }

    private fun copyFixture(resourceName: String): File {
        val input = javaClass.classLoader?.getResourceAsStream(resourceName)
            ?: error("Missing Desktop-generated test fixture: $resourceName")
        val file = File.createTempFile("desktop-snapshot-", ".db")
        input.use { source -> file.outputStream().use { target -> source.copyTo(target) } }
        file.deleteOnExit()
        return file
    }

    private fun sha256(file: File): String =
        java.security.MessageDigest.getInstance("SHA-256")
            .digest(file.readBytes())
            .joinToString("") { "%02x".format(it) }
}
