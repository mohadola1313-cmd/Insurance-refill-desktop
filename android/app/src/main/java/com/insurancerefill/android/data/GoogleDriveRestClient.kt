package com.insurancerefill.android.data

import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.security.MessageDigest
import java.time.Instant

data class DriveSnapshotObject(
    val fileId: String,
    val branch: String,
    val version: String,
    val sha256: String,
    val sizeBytes: Long
)

/**
 * Small Drive v3 REST transport. OAuth tokens are supplied by Google Identity
 * Services and are never persisted by this class.
 */
class GoogleDriveRestClient(
    private val maxSnapshotBytes: Long = 10L * 1024 * 1024
) {
    fun getAccountEmail(accessToken: String): String {
        val response = requestJson(
            "GET",
            "https://www.googleapis.com/drive/v3/about?fields=user(emailAddress)",
            accessToken
        )
        return response.getJSONObject("user").getString("emailAddress").trim().lowercase()
    }

    fun uploadImmutableSnapshot(
        accessToken: String,
        folderId: String,
        branch: String,
        version: String,
        updatedBy: String,
        packageBytes: ByteArray
    ): DriveSnapshotObject {
        require(folderId.isNotBlank()) { "Approved branch Drive folder is required." }
        require(branch.matches(Regex("[A-Za-z0-9_-]{1,32}"))) { "Branch ID is invalid." }
        require(packageBytes.isNotEmpty() && packageBytes.size.toLong() <= maxSnapshotBytes) {
            "Snapshot must be between 1 byte and 10 MB."
        }
        val hash = sha256(packageBytes)
        val boundary = "InsuranceRefill_" + java.util.UUID.randomUUID().toString().replace("-", "")
        val metadata = JSONObject()
            .put("name", "branch-${branch}-${version}.db.gz")
            .put("mimeType", "application/gzip")
            .put("parents", org.json.JSONArray().put(folderId))
            .put("appProperties", JSONObject()
                .put("application", "InsuranceRefillAndroid")
                .put("contentType", "branch-cloud-snapshot")
                .put("branch", branch)
                .put("version", version)
                .put("sha256", hash)
                .put("sizeBytes", packageBytes.size.toString())
                .put("updatedAt", Instant.now().toString())
                .put("updatedBy", updatedBy))
        val prefix = (
            "--$boundary\r\n" +
                "Content-Type: application/json; charset=UTF-8\r\n\r\n" +
                metadata.toString() + "\r\n" +
                "--$boundary\r\n" +
                "Content-Type: application/gzip\r\n\r\n"
            ).toByteArray(Charsets.UTF_8)
        val suffix = "\r\n--$boundary--\r\n".toByteArray(Charsets.UTF_8)
        val url = "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id,name,mimeType,size,parents,appProperties"
        val connection = (URL(url).openConnection() as HttpURLConnection).apply {
            requestMethod = "POST"
            doOutput = true
            connectTimeout = 20_000
            readTimeout = 60_000
            setRequestProperty("Authorization", "Bearer $accessToken")
            setRequestProperty("Content-Type", "multipart/related; boundary=$boundary")
            setFixedLengthStreamingMode(prefix.size.toLong() + packageBytes.size + suffix.size)
        }
        try {
            connection.outputStream.use { output ->
                output.write(prefix)
                output.write(packageBytes)
                output.write(suffix)
            }
            val body = readResponse(connection)
            val id = body.getString("id")
            return DriveSnapshotObject(id, branch, version, hash, packageBytes.size.toLong())
        } finally {
            connection.disconnect()
        }
    }

    /** Downloads an immutable snapshot and verifies the exact package bytes before returning. */
    fun downloadVerifiedSnapshot(
        accessToken: String,
        snapshot: DriveSnapshotObject,
        destinationDirectory: File
    ): File {
        require(snapshot.fileId.isNotBlank())
        require(snapshot.sizeBytes in 1..maxSnapshotBytes)
        if (!destinationDirectory.exists()) check(destinationDirectory.mkdirs())
        val target = File.createTempFile("branch-${snapshot.branch}-", ".db.gz", destinationDirectory)
        val connection = (URL("https://www.googleapis.com/drive/v3/files/${encodePath(snapshot.fileId)}?alt=media")
            .openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = 20_000
            readTimeout = 60_000
            setRequestProperty("Authorization", "Bearer $accessToken")
        }
        try {
            val status = connection.responseCode
            if (status !in 200..299) throw IllegalStateException("Google Drive download failed (HTTP $status).")
            var total = 0L
            connection.inputStream.use { input ->
                target.outputStream().use { output ->
                    val buffer = ByteArray(64 * 1024)
                    while (true) {
                        val count = input.read(buffer)
                        if (count < 0) break
                        total += count
                        require(total <= maxSnapshotBytes) { "Downloaded snapshot exceeds the 10 MB safety limit." }
                        output.write(buffer, 0, count)
                    }
                }
            }
            check(total == snapshot.sizeBytes) { "Downloaded snapshot size does not match the committed metadata." }
            check(sha256(target) == snapshot.sha256) { "Downloaded snapshot SHA-256 does not match the committed metadata." }
            return target
        } catch (error: Exception) {
            target.delete()
            throw error
        } finally {
            connection.disconnect()
        }
    }

    private fun requestJson(method: String, url: String, token: String): JSONObject {
        val connection = (URL(url).openConnection() as HttpURLConnection).apply {
            requestMethod = method
            connectTimeout = 20_000
            readTimeout = 30_000
            setRequestProperty("Authorization", "Bearer $token")
            setRequestProperty("Accept", "application/json")
        }
        try { return readResponse(connection) } finally { connection.disconnect() }
    }

    private fun readResponse(connection: HttpURLConnection): JSONObject {
        val status = connection.responseCode
        val stream = if (status in 200..299) connection.inputStream else connection.errorStream
        val text = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
        if (status !in 200..299) throw IllegalStateException("Google API request failed (HTTP $status): ${text.take(500)}")
        return JSONObject(text)
    }

    private fun sha256(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    private fun sha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().buffered().use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val count = input.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    private fun encodePath(value: String): String = URLEncoder.encode(value, "UTF-8").replace("+", "%20")
}
