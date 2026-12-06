package com.insurancerefill.android

import android.app.Activity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.google.android.gms.auth.api.identity.AuthorizationRequest
import com.google.android.gms.auth.api.identity.Identity
import com.google.android.gms.common.api.Scope
import com.insurancerefill.android.data.AndroidUpdateInfo
import com.insurancerefill.android.data.AndroidUpdateService
import com.insurancerefill.android.data.BranchSessionCoordinatorClient
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

@Composable
fun LoginScreen(onSignedIn: (String, String, String, String) -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val coordinator = remember { BranchSessionCoordinatorClient(BuildConfig.BRANCH_COORDINATOR_DEPLOYMENT_ID) }
    val updates = remember(context) { AndroidUpdateService(context) }
    var branch by remember { mutableStateOf("") }
    var userId by remember { mutableStateOf("") }
    var status by remember { mutableStateOf("سجّل الدخول باستخدام حساب Google المعتمد للفرع.") }
    var busy by remember { mutableStateOf(false) }
    var pendingAction by remember { mutableStateOf("") }
    var accessToken by remember { mutableStateOf<String?>(null) }
    var email by remember { mutableStateOf("") }
    var availableUpdate by remember { mutableStateOf<AndroidUpdateInfo?>(null) }

    fun finishAuthentication(token: String) {
        accessToken = token
        busy = true
        scope.launch {
            try {
                val accountEmail = withContext(Dispatchers.IO) {
                    com.insurancerefill.android.data.GoogleDriveRestClient().getAccountEmail(token)
                }
                email = accountEmail
                val action = pendingAction
                if (action == "requestAccess") {
                    val result = withContext(Dispatchers.IO) {
                        coordinator.request(token, "requestAccess", JSONObject().put("branch", branch.trim()).put("userId", userId.trim()))
                    }
                    status = if (result.optJSONObject("result")?.optBoolean("alreadySubmitted") == true) {
                        "طلب الوصول مُرسل بالفعل وينتظر مراجعة المسؤول."
                    } else {
                        "تم إرسال طلب الوصول بنجاح. انتظر موافقة المسؤول قبل تسجيل الدخول."
                    }
                } else {
                    val result = withContext(Dispatchers.IO) {
                        coordinator.request(token, "signIn", JSONObject().put("branch", branch.trim()).put("userId", userId.trim()))
                    }
                    val signedIn = result.optJSONObject("result") ?: error("استجابة تسجيل الدخول غير مكتملة.")
                    status = "تم التحقق من الحساب."
                    onSignedIn(token, branch.trim(), userId.trim(), accountEmail)
                }
            } catch (error: Exception) {
                status = error.message ?: "تعذر إكمال العملية."
            } finally {
                busy = false
                pendingAction = ""
            }
        }
    }

    val authLauncher = rememberLauncherForActivityResult(ActivityResultContracts.StartIntentSenderForResult()) { result ->
        if (result.resultCode == Activity.RESULT_OK) {
            try {
                val authorization = Identity.getAuthorizationClient(context).getAuthorizationResultFromIntent(result.data)
                val token = authorization.accessToken
                if (token.isNullOrBlank()) status = "لم تُرجع Google رمز وصول صالحًا." else finishAuthentication(token)
            } catch (error: Exception) {
                status = "تعذر إكمال تفويض Google: ${error.message ?: "خطأ غير معروف"}"
                busy = false
            }
        } else {
            status = "تم إلغاء تفويض Google."
            busy = false
        }
    }

    fun startAuthentication(action: String) {
        if (!branch.matches(Regex("[A-Za-z0-9_-]{1,32}")) || userId.isBlank()) {
            status = "أدخل كود الفرع ومعرّف المستخدم أولًا."
            return
        }
        if (!coordinator.isConfigured()) {
            status = "Deployment ID الخاص بالمنسق غير مضبوط في نسخة التطبيق."
            return
        }
        pendingAction = action
        busy = true
        status = "جارٍ فتح تفويض Google..."
        val request = AuthorizationRequest.builder()
            .setRequestedScopes(listOf(
                Scope("https://www.googleapis.com/auth/drive"),
                Scope("https://www.googleapis.com/auth/userinfo.email")
            ))
            .build()
        Identity.getAuthorizationClient(context).authorize(request)
            .addOnSuccessListener { authorization ->
                if (authorization.hasResolution()) {
                    val pending = authorization.pendingIntent
                    if (pending == null) {
                        status = "Google طلبت خطوة تفويض إضافية ولم تُرجع PendingIntent."
                        busy = false
                    } else authLauncher.launch(IntentSenderRequest.Builder(pending.intentSender).build())
                } else {
                    val token = authorization.accessToken
                    if (token.isNullOrBlank()) {
                        status = "لم تُرجع Google رمز وصول صالحًا."
                        busy = false
                    } else finishAuthentication(token)
                }
            }
            .addOnFailureListener { error ->
                status = "فشل تفويض Google: ${error.message ?: "خطأ غير معروف"}"
                busy = false
            }
    }

    Column(
        modifier = Modifier.fillMaxSize().padding(24.dp),
        verticalArrangement = Arrangement.Center
    ) {
        Text("Insurance Refill", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold)
        Text("بوابة إدارة إعادة صرف التأمين", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Spacer(Modifier.height(24.dp))
        OutlinedTextField(
            value = userId, onValueChange = { userId = it }, modifier = Modifier.fillMaxWidth(),
            label = { Text("معرّف المستخدم") }, singleLine = true, enabled = !busy
        )
        Spacer(Modifier.height(10.dp))
        OutlinedTextField(
            value = branch, onValueChange = { branch = it.trim() }, modifier = Modifier.fillMaxWidth(),
            label = { Text("كود الفرع") }, singleLine = true, enabled = !busy
        )
        Spacer(Modifier.height(16.dp))
        Button(onClick = { startAuthentication("signIn") }, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
            Text("تسجيل الدخول")
        }
        Button(onClick = { startAuthentication("requestAccess") }, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
            Text("طلب صلاحية الوصول")
        }
        Spacer(Modifier.height(18.dp))
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("حالة الحساب", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                Text(status, style = MaterialTheme.typography.bodyMedium)
                if (email.isNotBlank()) Text(email, style = MaterialTheme.typography.labelSmall)
            }
        }
        Spacer(Modifier.height(16.dp))
        Button(
            onClick = {
                busy = true
                status = "جارٍ فحص قناة التحديثات الرسمية..."
                scope.launch {
                    try {
                        availableUpdate = withContext(Dispatchers.IO) { updates.checkForUpdate() }
                        status = availableUpdate?.let { "يتوفر الإصدار ${it.versionName}. يمكنك تنزيل الحزمة الكاملة وتثبيتها." }
                            ?: "التطبيق محدّث إلى أحدث إصدار منشور."
                    } catch (error: Exception) {
                        status = "تعذر فحص التحديثات: ${error.message ?: "خطأ غير معروف"}"
                    } finally { busy = false }
                }
            },
            enabled = !busy,
            modifier = Modifier.fillMaxWidth()
        ) { Text("فحص التحديثات") }
        availableUpdate?.let { update ->
            Text("الإصدار المتاح: ${update.versionName}", style = MaterialTheme.typography.bodyMedium)
            Button(
                onClick = {
                    busy = true
                    scope.launch {
                        try {
                            status = withContext(Dispatchers.IO) { updates.downloadAndInstall(update) }
                        } catch (error: Exception) {
                            status = "فشل تثبيت التحديث: ${error.message ?: "خطأ غير معروف"}"
                        } finally { busy = false }
                    }
                },
                enabled = !busy,
                modifier = Modifier.fillMaxWidth()
            ) { Text("تنزيل وتثبيت التحديث") }
        }
        Spacer(Modifier.height(10.dp))
        Text(
            "يتم التحقق من هوية Google وموافقة الفرع مركزيًا. لا يُطلب تخزين كلمة مرور محلية على الجهاز.",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
    }
}

@Composable
fun LoginGate() {
    var authenticated by remember { mutableStateOf(false) }
    if (authenticated) InsuranceRefillApp()
    else LoginScreen { _, _, _, _ -> authenticated = true }
}
