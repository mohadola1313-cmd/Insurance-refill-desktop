package com.insurancerefill.android

import android.app.Activity
import android.provider.Settings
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
import com.insurancerefill.android.data.BranchCloudSession
import com.insurancerefill.android.data.BranchCloudSessionManager
import com.insurancerefill.android.data.BranchDatabaseRepository
import com.insurancerefill.android.data.BranchSessionCoordinatorClient
import com.insurancerefill.android.data.GoogleDriveRestClient
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.util.UUID

@Composable
fun DriveSetupScreen(modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val coordinator = remember { BranchSessionCoordinatorClient(BuildConfig.BRANCH_COORDINATOR_DEPLOYMENT_ID) }
    val repository = remember(context) { BranchDatabaseRepository(context) }
    val manager = remember(context) {
        BranchCloudSessionManager(context, repository, coordinator)
    }
    var branch by remember { mutableStateOf(BranchCloudSessionRegistry.activeSession?.branch.orEmpty()) }
    var accountEmail by remember { mutableStateOf("") }
    var accessToken by remember { mutableStateOf<String?>(null) }
    var pendingSession by remember { mutableStateOf<BranchCloudSession?>(null) }
    var status by remember { mutableStateOf("لم يتم ربط حساب Google بعد.") }
    var busy by remember { mutableStateOf(false) }

    fun verifyToken(token: String) {
        accessToken = token
        busy = true
        status = "جارٍ التحقق من حساب Google وصلاحيات Drive..."
        scope.launch {
            try {
                val email = withContext(Dispatchers.IO) { GoogleDriveRestClient().getAccountEmail(token) }
                accountEmail = email
                pendingSession = pendingSession?.copy(accessToken = token)
                BranchCloudSessionRegistry.activeSession?.let { active ->
                    BranchCloudSessionRegistry.update(active.copy(accessToken = token))
                }
                status = "تم التحقق من حساب Google: $email"
            } catch (error: Exception) {
                accessToken = null
                accountEmail = ""
                status = "فشل التحقق: ${error.message ?: "خطأ غير معروف"}"
            } finally { busy = false }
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
                if (token.isNullOrBlank()) status = "لم تُرجع Google رمز وصول صالحًا."
                else verifyToken(token)
            } catch (error: Exception) {
                status = "تعذر إكمال تفويض Google: ${error.message ?: "خطأ غير معروف"}"
            }
        } else status = "تم إلغاء تفويض Google."
    }

    fun resolvePending(choice: String) {
        val pending = pendingSession ?: return
        busy = true
        scope.launch {
            try {
                val resolved = withContext(Dispatchers.IO) { manager.resolveConflict(pending, choice) }
                BranchCloudSessionRegistry.activate(manager, resolved)
                pendingSession = null
                status = if (choice == "keep-local") {
                    "تم الاحتفاظ بالقاعدة المحلية. يجب رفع Snapshot موثقة قبل إغلاق الجلسة."
                } else {
                    "تمت استعادة آخر Snapshot سحابية بعد الاحتفاظ بنسخة استرداد محلية."
                }
            } catch (error: Exception) {
                status = "فشل حل التعارض: ${error.message ?: "خطأ غير معروف"}"
            } finally { busy = false }
        }
    }

    Column(
        modifier = modifier.fillMaxSize().padding(20.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Text("Google Drive وجلسة الفرع", style = MaterialTheme.typography.headlineSmall)
        Text(
            "يستخدم التطبيق حساب Google المعتمد للفرع. رمز الوصول يبقى في الذاكرة فقط ولا يُحفظ داخل قاعدة البيانات.",
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
        OutlinedTextField(
            value = branch,
            onValueChange = { branch = it.trim() },
            modifier = Modifier.fillMaxWidth(),
            label = { Text("كود الفرع") },
            singleLine = true,
            enabled = BranchCloudSessionRegistry.activeSession == null && pendingSession == null
        )
        Button(
            onClick = {
                status = "جارٍ طلب صلاحية Google Drive..."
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
                            if (pending == null) status = "Google طلبت خطوة تفويض إضافية لكن لم تُرجع PendingIntent."
                            else authorizationLauncher.launch(IntentSenderRequest.Builder(pending.intentSender).build())
                        } else {
                            val token = authorization.accessToken
                            if (token.isNullOrBlank()) status = "لم تُرجع Google رمز وصول صالحًا."
                            else verifyToken(token)
                        }
                    }
                    .addOnFailureListener { error -> status = "فشل تفويض Google: ${error.message ?: "خطأ غير معروف"}" }
            },
            enabled = !busy,
            modifier = Modifier.fillMaxWidth()
        ) { Text("تفويض حساب Google Drive") }

        Card(modifier = Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("حالة الحساب", style = MaterialTheme.typography.titleMedium)
                Text(status, style = MaterialTheme.typography.bodyMedium)
                if (accountEmail.isNotBlank()) Text("الحساب: $accountEmail", style = MaterialTheme.typography.labelMedium)
            }
        }

        Button(
            onClick = {
                val token = accessToken
                if (token == null) status = "يجب تفويض Google أولًا."
                else if (!branch.matches(Regex("[A-Za-z0-9_-]{1,32}"))) status = "أدخل كود فرع صحيحًا."
                else if (!coordinator.isConfigured()) status = "Deployment ID الخاص بـ Apps Script API غير مضبوط في إعدادات بناء التطبيق."
                else {
                    busy = true
                    status = "جارٍ حجز جلسة الفرع وفحص أحدث Snapshot..."
                    scope.launch {
                        try {
                            val deviceId = Settings.Secure.getString(context.contentResolver, Settings.Secure.ANDROID_ID)
                                ?: UUID.randomUUID().toString()
                            val acquired = withContext(Dispatchers.IO) { manager.acquire(token, branch, deviceId) }
                            if (acquired.readyForWork) {
                                BranchCloudSessionRegistry.activate(manager, acquired)
                                status = if (acquired.dirty) {
                                    "الجلسة نشطة، والقاعدة المحلية تحتاج إلى رفع أول Snapshot موثقة."
                                } else {
                                    "الجلسة نشطة. تم التحقق من أحدث Snapshot وربط قاعدة الفرع المحلية."
                                }
                            } else {
                                pendingSession = acquired
                                status = if (acquired.recoveryRequired) {
                                    "اكتُشف انقطاع سابق مع تغييرات غير مرفوعة. يلزم قرار استرداد قبل العمل."
                                } else {
                                    "النسخة المحلية تختلف عن آخر Snapshot سحابية. يلزم حل التعارض قبل العمل."
                                }
                            }
                        } catch (error: Exception) {
                            status = "تعذر بدء جلسة الفرع: ${error.message ?: "خطأ غير معروف"}"
                        } finally { busy = false }
                    }
                }
            },
            enabled = !busy && accessToken != null && BranchCloudSessionRegistry.activeSession == null && pendingSession == null,
            modifier = Modifier.fillMaxWidth()
        ) { Text("بدء جلسة عمل للفرع") }

        pendingSession?.let { pending ->
            Card(modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("استرداد / تعارض البيانات", style = MaterialTheme.typography.titleMedium)
                    Text(
                        "لن يبدأ العمل قبل اختيار مصدر البيانات. الاحتفاظ بالمحلي يجعله بحاجة إلى رفع؛ الاستعادة السحابية تحفظ نسخة محلية احتياطية أولًا.",
                        style = MaterialTheme.typography.bodySmall
                    )
                    Button(onClick = { resolvePending("keep-local") }, enabled = !busy && repository.hasLocalDatabase(pending.branch), modifier = Modifier.fillMaxWidth()) {
                        Text("الاحتفاظ بالبيانات المحلية")
                    }
                    Button(onClick = { resolvePending("restore-cloud") }, enabled = !busy && pending.preparedRemoteSnapshot != null, modifier = Modifier.fillMaxWidth()) {
                        Text("استعادة آخر نسخة سحابية")
                    }
                }
            }
        }

        BranchCloudSessionRegistry.activeSession?.let { active ->
            Card(modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("جلسة الفرع نشطة: ${active.branch}", style = MaterialTheme.typography.titleMedium)
                    Text("Fencing token: ${active.fencingToken}", style = MaterialTheme.typography.bodySmall)
                    Text(if (BranchCloudSessionRegistry.leaseHealthy) "اتصال المنسق: سليم" else "اتصال المنسق غير مؤكد؛ تم إيقاف الكتابة حتى استعادة الجلسة.")
                    Text(if (active.dirty) "الحالة: توجد تغييرات محلية تحتاج إلى رفع." else "الحالة: لا توجد تغييرات معلّمة للرفع.")
                    Button(
                        onClick = {
                            busy = true
                            scope.launch {
                                try {
                                    val updated = withContext(Dispatchers.IO) { manager.uploadAndCommit(active, accountEmail) }
                                    BranchCloudSessionRegistry.update(updated)
                                    status = "تم رفع Snapshot والتحقق منها واعتمادها لدى المنسق."
                                } catch (error: Exception) {
                                    if (error is com.insurancerefill.android.data.BranchCloudSyncException &&
                                        error.reopenedLocalSession != null) {
                                        BranchCloudSessionRegistry.update(active.copy(localSession = error.reopenedLocalSession, dirty = true))
                                    }
                                    status = "فشل الرفع: ${error.message ?: "خطأ غير معروف"}"
                                } finally { busy = false }
                            }
                        },
                        enabled = !busy && active.dirty,
                        modifier = Modifier.fillMaxWidth()
                    ) { Text("رفع التغييرات والتحقق منها") }
                    Button(
                        onClick = {
                            busy = true
                            scope.launch {
                                try {
                                    withContext(Dispatchers.IO) { manager.release(active) }
                                    BranchCloudSessionRegistry.clear()
                                    status = "تم إغلاق الجلسة بعد التحقق من حفظ التغييرات."
                                } catch (error: Exception) {
                                    if (error is com.insurancerefill.android.data.BranchCloudReleaseException &&
                                        error.reopenedLocalSession != null) {
                                        BranchCloudSessionRegistry.update(active.copy(localSession = error.reopenedLocalSession))
                                    }
                                    status = "تعذر إغلاق الجلسة بأمان: ${error.message ?: "خطأ غير معروف"}"
                                } finally { busy = false }
                            }
                        },
                        enabled = !busy && !active.dirty,
                        modifier = Modifier.fillMaxWidth()
                    ) { Text("إغلاق جلسة الفرع") }
                }
            }
        }

        Text(
            "لا يُسمح بالعمل قبل حجز الجلسة والتحقق من Snapshot. عند وجود تعارض أو انقطاع سابق، يجب حله أولًا.",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
    }
}
