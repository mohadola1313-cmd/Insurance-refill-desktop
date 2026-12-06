package com.insurancerefill.android.data

import org.json.JSONArray
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

/**
 * Authenticated Apps Script API Executable client.
 * Native OAuth bearer tokens are sent to scripts.run, not to a Web App URL.
 */
class BranchSessionCoordinatorClient(private val deploymentId: String) {
    fun isConfigured(): Boolean =
        deploymentId.matches(Regex("[A-Za-z0-9_-]{10,256}"))

    fun request(accessToken: String, action: String, payload: JSONObject = JSONObject()): JSONObject {
        check(isConfigured()) { "Apps Script API deployment ID is not configured in this build." }
        require(accessToken.isNotBlank()) { "Google OAuth access token is missing." }
        val args = JSONObject(payload.toString()).put("action", action)
        val requestBody = JSONObject()
            .put("function", "coordinatorApi")
            .put("parameters", JSONArray().put(args))
            .put("devMode", false)
        val url = "https://script.googleapis.com/v1/scripts/${deploymentId}:run"
        val connection = (URL(url).openConnection() as HttpURLConnection).apply {
            requestMethod = "POST"
            doOutput = true
            connectTimeout = 20_000
            readTimeout = 90_000
            setRequestProperty("Authorization", "Bearer $accessToken")
            setRequestProperty("Content-Type", "application/json; charset=UTF-8")
            setRequestProperty("Accept", "application/json")
        }
        try {
            connection.outputStream.use { it.write(requestBody.toString().toByteArray(Charsets.UTF_8)) }
            val status = connection.responseCode
            val raw = readBody(connection, status)
            val envelope = JSONObject(raw)
            val apiError = envelope.optJSONObject("error")
            if (apiError != null) {
                val detail = apiError.optJSONArray("details")?.optJSONObject(0)
                val message = detail?.optString("errorMessage")
                    ?: apiError.optString("message", "Apps Script execution failed.")
                throw IllegalStateException("COORDINATOR_EXECUTION_FAILED: $message")
            }
            check(envelope.optBoolean("done", false)) { "Apps Script execution did not complete." }
            val result = envelope.optJSONObject("response")?.optJSONObject("result")
                ?: throw IllegalStateException("Coordinator returned an invalid result object.")
            if (!result.optBoolean("ok", false)) {
                val code = result.optString("code", "COORDINATOR_REJECTED")
                val message = result.optString("message", "Branch coordinator rejected the request.")
                throw IllegalStateException("$code: $message")
            }
            return result
        } finally {
            connection.disconnect()
        }
    }

    fun acquire(accessToken: String, branch: String, sessionId: String, deviceId: String): JSONObject =
        request(accessToken, "acquire", JSONObject().put("branch", branch).put("sessionId", sessionId).put("deviceId", deviceId))

    fun heartbeat(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long): JSONObject =
        request(accessToken, "heartbeat", leasePayload(branch, sessionId, deviceId, fencingToken))

    fun markDirty(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long, localHash: String = ""): JSONObject =
        request(accessToken, "markDirty", leasePayload(branch, sessionId, deviceId, fencingToken).put("localHash", localHash))

    fun commitUpload(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long,
        expectedBaseVersion: String, version: String, operationId: String, snapshot: DriveSnapshotObject): JSONObject =
        request(accessToken, "commitUpload", leasePayload(branch, sessionId, deviceId, fencingToken)
            .put("expectedBaseVersion", expectedBaseVersion).put("version", version).put("operationId", operationId)
            .put("driveFileId", snapshot.fileId).put("sha256", snapshot.sha256).put("sizeBytes", snapshot.sizeBytes))

    fun resolveLocalConflict(accessToken: String, branch: String, sessionId: String, deviceId: String,
        fencingToken: Long, choice: String, localHash: String = ""): JSONObject =
        request(accessToken, "resolveLocalConflict", leasePayload(branch, sessionId, deviceId, fencingToken)
            .put("choice", choice).put("localHash", localHash))

    fun resolveRecovery(accessToken: String, branch: String, sessionId: String, deviceId: String,
        fencingToken: Long, choice: String, localHash: String = ""): JSONObject =
        request(accessToken, "resolveRecovery", leasePayload(branch, sessionId, deviceId, fencingToken)
            .put("choice", choice).put("localHash", localHash))

    fun release(accessToken: String, branch: String, sessionId: String, deviceId: String, fencingToken: Long): JSONObject =
        request(accessToken, "release", leasePayload(branch, sessionId, deviceId, fencingToken))

    private fun leasePayload(branch: String, sessionId: String, deviceId: String, fencingToken: Long) =
        JSONObject().put("branch", branch).put("sessionId", sessionId).put("deviceId", deviceId).put("fencingToken", fencingToken)

    private fun readBody(connection: HttpURLConnection, status: Int): String {
        val stream = if (status in 200..299) connection.inputStream else connection.errorStream
        val response = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
        if (status !in 200..299) {
            val message = try { JSONObject(response).optJSONObject("error")?.optString("message") }
                catch (_: Exception) { null }
            throw IllegalStateException("Apps Script API HTTP $status: ${message ?: response.take(500)}")
        }
        return response
    }
}
