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
        val connection = (URL(MANIFEST_URL).openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = 15_000
            readTimeout = 30_000
            setRequestProperty("Accept", "application/json")
            instanceFollowRedirects = true
        }
        try {
            val status = connection.responseCode
            check(status in 200..299) { "تعذر قراءة قناة التحديثات (HTTP $status)." }
            val manifest = connection.inputStream.bufferedReader(Charsets.UTF_8).use { JSONObject(it.readText()) }
            require(manifest.getString("packageName") == PACKAGE_NAME) { "قناة التحديث لا تخص هذا التطبيق." }
            val versionCode = manifest.getInt("versionCode")
            val versionName = manifest.getString("versionName")
            val sha256 = manifest.getString("sha256").lowercase()
            require(sha256.matches(Regex("[a-f0-9]{64}"))) { "بصمة APK في ملف التحديث غير صالحة." }
            val releaseTag = manifest.getString("releaseTag")
            val asset = manifest.getString("apkAsset")
            require(releaseTag.matches(Regex("android-v[0-9A-Za-z._-]{1,64}"))) { "وسم الإصدار غير صالح." }
            require(asset.matches(Regex("insurance-refill-[0-9A-Za-z._-]{1,64}\\.apk"))) { "اسم ملف APK غير صالح." }
            val apkUrl = "https://github.com/mohadola1313-cmd/Insurance-refill-desktop/releases/download/$releaseTag/$asset"
            val currentVersion = if (Build.VERSION.SDK_INT >= 28) {
                context.packageManager.getPackageInfo(context.packageName, 0).longVersionCode.toInt()
            } else {
                @Suppress("DEPRECATION")
                context.packageManager.getPackageInfo(context.packageName, 0).versionCode
            }
            return if (versionCode > currentVersion) AndroidUpdateInfo(versionCode, versionName, sha256, apkUrl) else null
        } finally {
            connection.disconnect()
        }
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
