package com.insurancerefill.android.data

import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.util.zip.GZIPOutputStream

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class SnapshotPackageReaderRobolectricTest {
    @Test
    fun expandsDesktopGzipPackageWithoutChangingOriginalPackage() {
        val source = File.createTempFile("desktop-snapshot-", ".db.gz")
        val payload = "SQLite format 3\u0000synthetic-db-content".toByteArray(Charsets.US_ASCII)
        GZIPOutputStream(source.outputStream()).use { it.write(payload) }
        val originalHash = sha256(source)

        val prepared = SnapshotPackageReader().prepare(source, source.parentFile!!)

        assertTrue(prepared.wasCompressed)
        assertArrayEquals(payload, prepared.file.readBytes())
        assertEquals(originalHash, sha256(source))
        assertEquals(sha256(prepared.file), prepared.databaseSha256)
        prepared.file.delete()
    }

    @Test
    fun acceptsRawSqliteSnapshotWithoutCopyingOrModifyingIt() {
        val source = File.createTempFile("desktop-snapshot-", ".db")
        source.writeBytes("SQLite format 3\u0000raw-db".toByteArray(Charsets.US_ASCII))
        val before = sha256(source)

        val prepared = SnapshotPackageReader().prepare(source, source.parentFile!!)

        assertFalse(prepared.wasCompressed)
        assertEquals(source.canonicalPath, prepared.file.canonicalPath)
        assertEquals(before, sha256(source))
    }

    @Test
    fun rejectsNonSqliteUncompressedPayload() {
        val source = File.createTempFile("not-sqlite-", ".gz")
        GZIPOutputStream(source.outputStream()).use { it.write("not a database".toByteArray()) }
        try {
            SnapshotPackageReader().prepare(source, source.parentFile!!)
            fail("Invalid payload must be rejected")
        } catch (expected: IllegalArgumentException) {
            assertTrue(expected.message.orEmpty().contains("SQLite database"))
        }
    }

    private fun sha256(file: File): String =
        java.security.MessageDigest.getInstance("SHA-256")
            .digest(file.readBytes())
            .joinToString("") { "%02x".format(it) }
}
