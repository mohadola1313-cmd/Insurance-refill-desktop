package com.insurancerefill.android.data

import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

/**
 * Authenticated client for the Apps Script branch coordinator.
 * The endpoint must be deployed to execute as the accessing Google user.
 */
class BranchSessionCoordinatorClient(private val webAppUrl: String) {
    fun isConfigured(): Boolean = webAppUrl.startsWith("https://script.google.com/macros/s/") &&
        webAppUrl.endsWith("/exec")

    fun request(accessToken: String, action: String, payload: JSONObject = JSONObject()): JSONObject {
        check(isConfigured()) { "Branch coordinator URL is not configured in this build." }
        val body = JSONObject(payload.toString()).put("action", action)
        val connection = (URL(webAppUrl).openConnection() as HttpURLConnection).apply {
            requestMethod = "POST"
            instanceFollowRedirects = false
            doOutput = true
            connectTimeout = 20_000
            readTimeout = 40_000
            setRequestProperty("Authorization", "Bearer $accessToken")
            setRequestProperty("Content-Type", "application/json; charset=UTF-8")
            setRequestProperty("Accept", "application/json")
        }
        try {
            connection.outputStream.use { it.write(body.toString().toByteArray(Charsets.UTF_8)) }
            val status = connection.responseCode
            // Apps Script ContentService may redirect the completed response to a
            // short-lived script.googleusercontent.com URL. The POST has already
            // executed; retrieve that response URL with GET, never replay the POST.
            val response = if (status in 300..399) {
                val location = connection.getHeaderField("Location")
                    ?: throw IllegalStateException("Apps Script returned a redirect without a response URL.")
                val redirectedUrl = URL(webAppUrl).toURI().resolve(location).toURL()
                check(redirectedUrl.protocol.equals("https", ignoreCase = true) &&
                    (redirectedUrl.host.equals("script.googleusercontent.com", ignoreCase = true) ||
                        redirectedUrl.host.equals("script.google.com", ignoreCase = true))) {
                    "Apps Script redirected the coordinator response to an untrusted host."
                }
                readRedirectResponse(redirectedUrl)
            } else {
                readBody(connection, status)
            }
            val json = JSONObject(response)
            if (!json.optBoolean("ok", false)) {
                val code = json.optString("code", "COORDINATOR_REJECTED")
                val message = json.optString("message", "Branch coordinator rejected the request.")
                throw IllegalStateException("$code: $message")
            }
            return json
        } finally {
            connection.disconnect()
        }
    }

    fun acquire(accessToken: String, branch: String, sessionId: String, deviceId: String): JSONObject =
        request(accessToken, "acquire", JSONObject()
            .put("branch", branch).put("sessionId", sessionId).put("deviceId", deviceId))

    fun heartbeat(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long): JSONObject =
        request(accessToken, "heartbeat", leasePayload(branch, sessionId, deviceId, fencingToken))

    fun markDirty(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long, localHash: String): JSONObject =
        request(accessToken, "markDirty", leasePayload(branch, sessionId, deviceId, fencingToken).put("localHash", localHash))

    fun commitUpload(
        accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long,
        expectedBaseVersion: String, version: String, operationId: String,
        snapshot: DriveSnapshotObject
    ): JSONObject = request(accessToken, "commitUpload", leasePayload(branch, sessionId, deviceId, fencingToken)
        .put("expectedBaseVersion", expectedBaseVersion)
        .put("version", version)
        .put("operationId", operationId)
        .put("driveFileId", snapshot.fileId)
        .put("sha256", snapshot.sha256)
        .put("sizeBytes", snapshot.sizeBytes))

    fun resolveLocalConflict(
        accessToken: String, branch: String, sessionId: String, deviceId: String,
        fencingToken: Long, choice: String, localHash: String = ""
    ): JSONObject = request(accessToken, "resolveLocalConflict", leasePayload(branch, sessionId, deviceId, fencingToken)
        .put("choice", choice).put("localHash", localHash))

    fun resolveRecovery(
        accessToken: String, branch: String, sessionId: String, deviceId: String,
        fencingToken: Long, choice: String, localHash: String = ""
    ): JSONObject = request(accessToken, "resolveRecovery", leasePayload(branch, sessionId, deviceId, fencingToken)
        .put("choice", choice).put("localHash", localHash))

    fun release(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long): JSONObject =
        request(accessToken, "release", leasePayload(branch, sessionId, deviceId, fencingToken))

    private fun leasePayload(branch: String, sessionId: String, deviceId: String, fencingToken: Long) =
        JSONObject().put("branch", branch).put("sessionId", sessionId)
            .put("deviceId", deviceId).put("fencingToken", fencingToken)

    private fun readRedirectResponse(url: URL): String {
        val redirected = (url.openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = 20_000
            readTimeout = 40_000
        }
        try { return readBody(redirected, redirected.responseCode) }
        finally { redirected.disconnect() }
    }

    private fun readBody(connection: HttpURLConnection, status: Int): String {
        val stream = if (status in 200..299) connection.inputStream else connection.errorStream
        val response = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
        if (status !in 200..299) throw IllegalStateException("Branch coordinator HTTP $status: ${response.take(500)}")
        return response
    }
}
