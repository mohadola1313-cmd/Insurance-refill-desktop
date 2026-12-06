package com.insurancerefill.android.data

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.core.content.FileProvider
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest

data class AndroidUpdateInfo(
    val versionCode: Int,
    val versionName: String,
    val sha256: String,
    val apkUrl: String
)

class AndroidUpdateService(private val context: Context) {
    companion object {
        private const val PACKAGE_NAME = "com.insurancerefill.android"
        private const val MANIFEST_URL =
            "https://github.com/mohadola1313-cmd/Insurance-refill-desktop/releases/latest/download/latest-android.json"
        private const val MAX_APK_BYTES = 200L * 1024L * 1024L
    }

    fun checkForUpdate(): AndroidUpdateInfo? {
        val releasesUrl = "https://api.github.com/repos/mohadola1313-cmd/Insurance-refill-desktop/releases?per_page=100"
        val connection = (URL(releasesUrl).openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = 15_000
            readTimeout = 30_000
            setRequestProperty("Accept", "application/vnd.github+json")
            setRequestProperty("X-GitHub-Api-Version", "2022-11-28")
        }
        val manifest: JSONObject
        val apkUrl: String
        try {
            val status = connection.responseCode
            check(status in 200..299) { "تعذر قراءة قناة التحديثات (HTTP $status)." }
            val releases = org.json.JSONArray(connection.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() })
            var release: JSONObject? = null
            for (index in 0 until releases.length()) {
                val candidate = releases.getJSONObject(index)
                if (candidate.optString("tag_name").startsWith("android-v") && !candidate.optBoolean("draft") && !candidate.optBoolean("prerelease")) {
                    release = candidate
                    break
                }
            }
            val selected = release ?: return null
            val assets = selected.optJSONArray("assets") ?: error("الإصدار لا يحتوي على ملفات.")
            var manifestUrl: String? = null
            for (index in 0 until assets.length()) {
                val asset = assets.getJSONObject(index)
                if (asset.optString("name") == "latest-android.json") manifestUrl = asset.optString("browser_download_url")
            }
            val url = manifestUrl ?: error("ملف latest-android.json غير موجود في آخر إصدار Android.")
            val manifestConnection = (URL(url).openConnection() as HttpURLConnection).apply { connectTimeout = 15_000; readTimeout = 30_000 }
            try {
                check(manifestConnection.responseCode in 200..299) { "تعذر تنزيل ملف بيانات الإصدار." }
                manifest = JSONObject(manifestConnection.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() })
            } finally { manifestConnection.disconnect() }
            val apkName = manifest.getString("apkAsset")
            var assetUrl: String? = null
            for (index in 0 until assets.length()) {
                val asset = assets.getJSONObject(index)
                if (asset.optString("name") == apkName) assetUrl = asset.optString("browser_download_url")
            }
            apkUrl = assetUrl ?: error("ملف APK الكامل غير موجود في الإصدار.")
        } finally { connection.disconnect() }
        require(manifest.getString("packageName") == PACKAGE_NAME) { "قناة التحديث لا تخص هذا التطبيق." }
        val versionCode = manifest.getInt("versionCode")
        val versionName = manifest.getString("versionName")
        val sha256 = manifest.getString("sha256").lowercase()
        require(sha256.matches(Regex("[a-f0-9]{64}"))) { "بصمة APK في ملف التحديث غير صالحة." }
        require(apkUrl.startsWith("https://github.com/mohadola1313-cmd/Insurance-refill-desktop/releases/download/")) { "رابط ملف التحديث ليس من مستودع الإصدارات المعتمد." }
        val packageInfo = context.packageManager.getPackageInfo(context.packageName, 0)
        val currentVersion = if (Build.VERSION.SDK_INT >= 28) packageInfo.longVersionCode.toInt() else { @Suppress("DEPRECATION") packageInfo.versionCode }
        return if (versionCode > currentVersion) AndroidUpdateInfo(versionCode, versionName, sha256, apkUrl) else null
    }
    fun downloadAndInstall(update: AndroidUpdateInfo): String {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !context.packageManager.canRequestPackageInstalls()) {
            val settings = Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            context.startActivity(settings)
            return "اسمح للتطبيق بتثبيت التحديثات من هذا المصدر، ثم ارجع واضغط تثبيت التحديث."
        }
        val directory = File(context.cacheDir, "updates")
        if (!directory.exists()) check(directory.mkdirs()) { "تعذر إنشاء مجلد التحديث." }
        val apk = File(directory, "insurance-refill-update.apk")
        val connection = (URL(update.apkUrl).openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = 20_000
            readTimeout = 90_000
            instanceFollowRedirects = true
        }
        try {
            val status = connection.responseCode
            check(status in 200..299) { "تعذر تنزيل التحديث (HTTP $status)." }
            val declaredLength = connection.contentLengthLong
            require(declaredLength <= MAX_APK_BYTES) { "حجم التحديث أكبر من الحد المسموح." }
            var total = 0L
            val digest = MessageDigest.getInstance("SHA-256")
            connection.inputStream.use { input ->
                apk.outputStream().use { output ->
                    val buffer = ByteArray(64 * 1024)
                    while (true) {
                        val count = input.read(buffer)
                        if (count < 0) break
                        total += count
                        require(total <= MAX_APK_BYTES) { "حجم التحديث أكبر من الحد المسموح." }
                        digest.update(buffer, 0, count)
                        output.write(buffer, 0, count)
                    }
                }
            }
            val actualHash = digest.digest().joinToString("") { "%02x".format(it) }
            check(actualHash == update.sha256) { "فشل التحقق من SHA-256؛ لن يتم تثبيت الملف." }
            val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apk)
            val install = Intent(Intent.ACTION_VIEW)
                .setDataAndType(uri, "application/vnd.android.package-archive")
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            context.startActivity(install)
            return "تم التحقق من الملف. أكّد التثبيت في نافذة Android."
        } catch (error: Exception) {
            apk.delete()
            throw error
        } finally {
            connection.disconnect()
        }
    }
}
