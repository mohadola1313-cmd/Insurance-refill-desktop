package com.insurancerefill.android.data

import java.io.File
import java.security.MessageDigest
import java.util.zip.GZIPInputStream

data class PreparedSnapshot(
    val file: File,
    val sourceSha256: String,
    val databaseSha256: String,
    val wasCompressed: Boolean
)

/**
 * Converts the Desktop 2.0.8 .db.gz cloud package into a temporary raw SQLite
 * file for inspection. The supplied package is never modified.
 */
class SnapshotPackageReader(
    private val maxCompressedBytes: Long = 50L * 1024 * 1024,
    private val maxDatabaseBytes: Long = 250L * 1024 * 1024
) {
    fun prepare(source: File, temporaryDirectory: File): PreparedSnapshot {
        require(source.isFile && source.length() > 0L) { "Snapshot package is missing or empty." }
        require(source.length() <= maxCompressedBytes || isRawSqlite(source)) {
            "Compressed snapshot exceeds the 50 MB safety limit."
        }
        val sourceHash = sha256(source)
        if (isRawSqlite(source)) {
            require(source.length() <= maxDatabaseBytes) { "SQLite snapshot exceeds the 250 MB safety limit." }
            return PreparedSnapshot(source, sourceHash, sourceHash, false)
        }

        require(isGzip(source)) { "Unsupported snapshot file. Select a raw SQLite database or Desktop .db.gz package." }
        if (!temporaryDirectory.exists()) require(temporaryDirectory.mkdirs()) { "Could not create snapshot staging directory." }
        val output = File.createTempFile("desktop-snapshot-", ".db", temporaryDirectory)
        try {
            var total = 0L
            GZIPInputStream(source.inputStream().buffered()).use { input ->
                output.outputStream().buffered().use { target ->
                    val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                    while (true) {
                        val read = input.read(buffer)
                        if (read < 0) break
                        total += read
                        require(total <= maxDatabaseBytes) { "Expanded SQLite snapshot exceeds the 250 MB safety limit." }
                        target.write(buffer, 0, read)
                    }
                }
            }
            require(isRawSqlite(output)) { "Desktop snapshot package did not contain a SQLite database." }
            return PreparedSnapshot(output, sourceHash, sha256(output), true)
        } catch (error: Exception) {
            output.delete()
            throw error
        }
    }

    private fun isGzip(file: File): Boolean =
        file.inputStream().use { input -> input.read() == 0x1f && input.read() == 0x8b }

    private fun isRawSqlite(file: File): Boolean {
        val expected = "SQLite format 3\u0000".toByteArray(Charsets.US_ASCII)
        return file.inputStream().use { input ->
            val actual = ByteArray(expected.size)
            var offset = 0
            while (offset < actual.size) {
                val read = input.read(actual, offset, actual.size - offset)
                if (read < 0) return@use false
                offset += read
            }
            actual.contentEquals(expected)
        }
    }

    private fun sha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().buffered().use { input ->
            val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }
}
