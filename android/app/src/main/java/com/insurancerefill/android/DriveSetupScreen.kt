package com.insurancerefill.android

import android.app.Activity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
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
import androidx.compose.ui.unit.dp
import com.google.android.gms.auth.api.identity.AuthorizationRequest
import com.google.android.gms.auth.api.identity.Identity
import com.google.android.gms.common.api.Scope
import com.insurancerefill.android.data.BranchSessionCoordinatorClient
import com.insurancerefill.android.data.GoogleDriveRestClient
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

@Composable
fun DriveSetupScreen(modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var branch by remember { mutableStateOf("") }
    var accountEmail by remember { mutableStateOf("") }
    var accessToken by remember { mutableStateOf<String?>(null) }
    var status by remember { mutableStateOf("لم يتم ربط حساب Google بعد.") }
    var busy by remember { mutableStateOf(false) }

    fun verifyToken(token: String) {
        accessToken = token
        busy = true
        status = "جارٍ التحقق من حساب Google وصلاحيات Drive..."
        scope.launch {
            try {
                val email = withContext(Dispatchers.IO) {
                    GoogleDriveRestClient().getAccountEmail(token)
                }
                accountEmail = email
                status = "تم التحقق من حساب Google: $email"
            } catch (error: Exception) {
                accessToken = null
                accountEmail = ""
                status = "فشل التحقق: ${error.message ?: "خطأ غير معروف"}"
            } finally {
                busy = false
            }
        }
    }

    val authorizationLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK) {
            try {
                val authorization = Identity.getAuthorizationClient(context)
                    .getAuthorizationResultFromIntent(result.data)
                val token = authorization.accessToken
                if (token.isNullOrBlank()) {
                    status = "لم تُرجع Google رمز وصول صالحًا."
                } else {
                    verifyToken(token)
                }
            } catch (error: Exception) {
                status = "تعذر إكمال تفويض Google: ${error.message ?: "خطأ غير معروف"}"
            }
        } else {
            status = "تم إلغاء تفويض Google."
        }
    }

    Column(
        modifier = modifier.fillMaxSize().padding(20.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Text("ربط Google Drive", style = MaterialTheme.typography.headlineSmall)
        Text(
            "يستخدم التطبيق حساب Google المعتمد للفرع. رمز الوصول يبقى في الذاكرة فقط ولا يُحفظ كملف أو داخل قاعدة البيانات.",
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
        OutlinedTextField(
            value = branch,
            onValueChange = { branch = it.trim() },
            modifier = Modifier.fillMaxWidth(),
            label = { Text("كود الفرع") },
            singleLine = true
        )
        Button(
            onClick = {
                status = "جارٍ طلب صلاحية Google Drive..."
                val request = AuthorizationRequest.builder()
                    .setRequestedScopes(listOf(Scope("https://www.googleapis.com/auth/drive")))
                    .build()
                Identity.getAuthorizationClient(context).authorize(request)
                    .addOnSuccessListener { authorization ->
                        if (authorization.hasResolution()) {
                            val pending = authorization.pendingIntent
                            if (pending == null) {
                                status = "Google طلبت خطوة تفويض إضافية لكن لم تُرجع PendingIntent."
                            } else {
                                authorizationLauncher.launch(
                                    IntentSenderRequest.Builder(pending.intentSender).build()
                                )
                            }
                        } else {
                            val token = authorization.accessToken
                            if (token.isNullOrBlank()) status = "لم تُرجع Google رمز وصول صالحًا."
                            else verifyToken(token)
                        }
                    }
                    .addOnFailureListener { error ->
                        status = "فشل تفويض Google: ${error.message ?: "خطأ غير معروف"}"
                    }
            },
            enabled = !busy,
            modifier = Modifier.fillMaxWidth()
        ) {
            Text(if (busy) "جارٍ التحقق..." else "تفويض حساب Google Drive")
        }

        Card(modifier = Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("حالة الحساب", style = MaterialTheme.typography.titleMedium)
                Text(status, style = MaterialTheme.typography.bodyMedium)
                if (accountEmail.isNotBlank()) {
                    Text("الحساب: $accountEmail", style = MaterialTheme.typography.labelMedium)
                }
            }
        }

        Button(
            onClick = {
                val token = accessToken
                if (token == null) {
                    status = "يجب تفويض Google أولًا."
                } else if (!branch.matches(Regex("[A-Za-z0-9_-]{1,32}"))) {
                    status = "أدخل كود فرع صحيحًا."
                } else if (!BranchSessionCoordinatorClient(BuildConfig.BRANCH_COORDINATOR_URL).isConfigured()) {
                    status = "عنوان Branch Coordinator غير مضبوط في إعدادات بناء التطبيق."
                } else {
                    busy = true
                    status = "جارٍ التحقق من صلاحية الفرع لدى المنسق..."
                    scope.launch {
                        try {
                            val response = withContext(Dispatchers.IO) {
                                BranchSessionCoordinatorClient(BuildConfig.BRANCH_COORDINATOR_URL)
                                    .request(token, "state", JSONObject().put("branch", branch))
                            }
                            val state = response.optJSONObject("state")
                            val snapshot = state?.optJSONObject("snapshot")
                            val version = snapshot?.optString("version").orEmpty()
                            val recovery = state?.optJSONObject("recovery")
                            status = buildString {
                                append("المنسق متصل والفرع مصرح به.")
                                if (version.isNotBlank()) append(" آخر نسخة سحابية: $version.")
                                if (recovery?.optBoolean("required", false) == true) append(" توجد حالة استعادة معلقة.")
                            }
                        } catch (error: Exception) {
                            status = "فشل اتصال المنسق: ${error.message ?: "خطأ غير معروف"}"
                        } finally {
                            busy = false
                        }
                    }
                }
            },
            enabled = !busy && accessToken != null,
            modifier = Modifier.fillMaxWidth()
        ) {
            Text("التحقق من صلاحية الفرع والمنسق")
        }

        Text(
            "لا يبدأ التطبيق جلسة عمل أو يرفع بيانات من هذه الشاشة حتى تكتمل إعدادات OAuth والمنسق ومجلد الفرع.",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
    }
}
