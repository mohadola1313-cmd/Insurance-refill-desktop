package com.insurancerefill.android

import android.net.Uri
import android.provider.OpenableColumns
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import com.insurancerefill.android.data.AndroidReferenceManager
import com.insurancerefill.android.data.AndroidSalesImportEngine
import com.insurancerefill.android.data.BranchDatabaseRepository
import com.insurancerefill.android.data.BranchDatabaseSession
import com.insurancerefill.android.data.ImportPreview
import com.insurancerefill.android.data.ImportResult
import com.insurancerefill.android.data.ReferencePreviewResult
import com.insurancerefill.android.data.SnapshotPackageReader
import com.insurancerefill.android.data.WorkbookReadResult
import com.insurancerefill.android.data.XlsxWorkbookReader
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File

@Composable
fun LocalImportScreen(modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val repository = remember(context) { BranchDatabaseRepository(context) }
    val reader = remember { XlsxWorkbookReader() }

    var branch by remember { mutableStateOf("") }
    var snapshotFile by remember { mutableStateOf<File?>(null) }
    var masterFile by remember { mutableStateOf<File?>(null) }
    var milkFile by remember { mutableStateOf<File?>(null) }
    var salesFile by remember { mutableStateOf<File?>(null) }
    var session by remember { mutableStateOf<BranchDatabaseSession?>(null) }
    var parsedWorkbook by remember { mutableStateOf<WorkbookReadResult?>(null) }
    var preview by remember { mutableStateOf<ImportPreview?>(null) }
    var result by remember { mutableStateOf<ImportResult?>(null) }
    var masterReferencePreview by remember { mutableStateOf<ReferencePreviewResult?>(null) }
    var milkReferencePreview by remember { mutableStateOf<ReferencePreviewResult?>(null) }
    var keepSavedMilk by remember { mutableStateOf(true) }
    var keepMilk by remember { mutableStateOf(false) }
    var busy by remember { mutableStateOf(false) }
    var status by remember { mutableStateOf("الاستيراد المحلي يعمل دون اتصال سحابي في هذه المرحلة.") }

    val localDatabaseExists = branch.matches(Regex("[A-Za-z0-9_-]{1,32}")) && repository.hasLocalDatabase(branch)

    DisposableEffect(session) {
        onDispose { session?.close() }
    }

    fun copyPicked(uri: Uri, prefix: String, callback: (File) -> Unit) {
        scope.launch {
            busy = true
            try {
                val file = withContext(Dispatchers.IO) {
                    val originalName = context.contentResolver.query(
                        uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null
                    )?.use { cursor ->
                        if (cursor.moveToFirst()) cursor.getString(0) else null
                    } ?: uri.lastPathSegment ?: "$prefix.bin"
                    val safeName = originalName.substringAfterLast('/').replace(Regex("[^A-Za-z0-9._-]"), "_")
                    val target = File(context.cacheDir, "$prefix-${System.currentTimeMillis()}-$safeName")
                    val maxBytes = when {
                        prefix != "desktop-snapshot" -> 64L * 1024 * 1024
                        safeName.endsWith(".gz", ignoreCase = true) -> 50L * 1024 * 1024
                        else -> 250L * 1024 * 1024
                    }
                    try {
                        context.contentResolver.openInputStream(uri)?.use { input ->
                            target.outputStream().buffered().use { output ->
                                val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                                var copied = 0L
                                while (true) {
                                    val read = input.read(buffer)
                                    if (read < 0) break
                                    copied += read
                                    require(copied <= maxBytes) {
                                        if (prefix == "desktop-snapshot" && safeName.endsWith(".gz", true)) "حجم Snapshot المضغوط يتجاوز 50 MB."
                                        else if (prefix == "desktop-snapshot") "حجم قاعدة البيانات يتجاوز 250 MB."
                                        else "حجم ملف Excel يتجاوز 64 MB."
                                    }
                                    output.write(buffer, 0, read)
                                }
                            }
                        } ?: error("تعذر قراءة الملف المحدد.")
                        target
                    } catch (error: Exception) {
                        target.delete()
                        throw error
                    }
                }
                callback(file)
                status = "تم اختيار الملف: ${file.name}"
            } catch (error: Exception) {
                status = error.message ?: "تعذر فتح الملف."
            } finally {
                busy = false
            }
        }
    }

    val snapshotPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) copyPicked(uri, "desktop-snapshot") { snapshotFile = it }
    }
    val masterPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) copyPicked(uri, "master") {
            masterFile = it
            masterReferencePreview = null
        }
    }
    val milkPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) copyPicked(uri, "milk") {
            milkFile = it
            milkReferencePreview = null
        }
    }
    val salesPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) {
            copyPicked(uri, "sales") {
                salesFile = it
                parsedWorkbook = null
                preview = null
                result = null
            }
        }
    }

    Column(
        modifier = modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        Text("البيانات والاستيراد المحلي", style = MaterialTheme.typography.headlineSmall)
        Text(
            "مرجعية التوافق: Windows Desktop 2.0.8. لا يوجد رفع إلى Drive أو تعديل لقاعدة المصدر.",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )

        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("1. فتح قاعدة الفرع", style = MaterialTheme.typography.titleMedium)
                OutlinedTextField(
                    value = branch,
                    onValueChange = { if (session == null) branch = it.trim() },
                    modifier = Modifier.fillMaxWidth(),
                    label = { Text("Branch ID") },
                    singleLine = true,
                    enabled = session == null
                )
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                    Button(onClick = { snapshotPicker.launch(arrayOf("*/*")) }, enabled = session == null && !busy && !localDatabaseExists) {
                        Text("اختيار Snapshot (.db / .db.gz)")
                    }
                    Text(if (localDatabaseExists) "توجد قاعدة محلية؛ لن يتم استبدالها." else snapshotFile?.name ?: "لم يتم اختيار ملف")
                }
                Button(
                    onClick = {
                        scope.launch {
                            busy = true
                            try {
                                val opened = withContext(Dispatchers.IO) {
                                    require(branch.matches(Regex("[A-Za-z0-9_-]{1,32}"))) { "أدخل Branch ID صحيحًا." }
                                    if (repository.hasLocalDatabase(branch)) {
                                        repository.openExistingBranchDatabase(branch)
                                    } else {
                                        val source = snapshotFile ?: error("اختر Desktop Snapshot (.db أو .db.gz) لأول استخدام.")
                                        val prepared = SnapshotPackageReader().prepare(source, context.cacheDir)
                                        try {
                                            repository.openFromValidatedSnapshot(prepared.file, branch)
                                        } finally {
                                            if (prepared.wasCompressed) prepared.file.delete()
                                        }
                                    }
                                }
                                session = opened
                                status = if (localDatabaseExists) {
                                    "تم فتح قاعدة الفرع المحلية الحالية دون استبدالها."
                                } else {
                                    "تم فتح قاعدة الفرع بعد فحص Snapshot. ملف المصدر لم يتغير."
                                }
                            } catch (error: Exception) {
                                status = error.message ?: "تعذر فتح قاعدة الفرع."
                            } finally {
                                busy = false
                            }
                        }
                    },
                    enabled = session == null && !busy && branch.isNotBlank()
                ) { Text("فحص وفتح قاعدة الفرع") }
                if (session != null) {
                    Text("الفرع النشط: ${session?.branch}", color = MaterialTheme.colorScheme.primary)
                    Button(onClick = {
                        session?.close()
                        session = null
                        parsedWorkbook = null
                        preview = null
                        result = null
                        status = "تم إغلاق قاعدة الفرع."
                    }, enabled = !busy) { Text("إغلاق الجلسة المحلية") }
                }
            }
        }

        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("2. تحديث ملفات المرجع", style = MaterialTheme.typography.titleMedium)
                Text("يتم دمج الأكواد الجديدة مع الموجودة. لا تُحذف الأكواد القديمة عند رفع Master أو Milk.", style = MaterialTheme.typography.bodySmall)
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = { masterPicker.launch(arrayOf("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")) }, enabled = session != null && !busy) { Text("اختيار Master") }
                    Text(masterFile?.name ?: "لم يتم اختيار ملف")
                }
                Button(onClick = {
                    val active = session
                    val file = masterFile
                    if (active != null && file != null) scope.launch {
                        busy = true
                        try {
                            val merged = withContext(Dispatchers.IO) { AndroidReferenceManager(active).mergeMasterWorkbook(file) }
                            preview = null
                            result = null
                            status = "Master: تمت إضافة ${merged.addedCodes} كود جديد. الإجمالي ${merged.totalCodes}."
                        } catch (error: Exception) { status = error.message ?: "فشل تحديث Master." }
                        finally { busy = false }
                    }
                }, enabled = session != null && masterFile != null && !busy) { Text("دمج تحديثات Master") }

                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = { milkPicker.launch(arrayOf("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")) }, enabled = session != null && !busy) { Text("اختيار Milk") }
                    Text(milkFile?.name ?: "لم يتم اختيار ملف")
                }
                Button(onClick = {
                    val active = session
                    val file = milkFile
                    if (active != null && file != null) scope.launch {
                        busy = true
                        try {
                            val merged = withContext(Dispatchers.IO) { AndroidReferenceManager(active).mergeMilkWorkbook(file) }
                            preview = null
                            result = null
                            status = "Milk: تمت إضافة ${merged.addedCodes} كود جديد. الإجمالي ${merged.totalCodes}."
                        } catch (error: Exception) { status = error.message ?: "فشل تحديث Milk." }
                        finally { busy = false }
                    }
                }, enabled = session != null && milkFile != null && !busy) { Text("دمج تحديثات Milk") }
            }
        }

        Card(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("2. تحديث ملفات المرجع", style = MaterialTheme.typography.titleMedium)
                Text(
                    "Master: مقارنة ثم استبدال القائمة بعد التأكيد، مع الحفاظ على المبيعات والمتابعة والتعديلات اليدوية. Milk: استبدال أو دمج القائمة حسب اختيارك.",
                    style = MaterialTheme.typography.bodySmall
                )

                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = { masterPicker.launch(arrayOf("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")) }, enabled = session != null && !busy) { Text("اختيار Master") }
                    Text(masterFile?.name ?: "لم يتم اختيار ملف")
                }
                Button(onClick = {
                    val active = session
                    val file = masterFile
                    if (active != null && file != null) scope.launch {
                        busy = true
                        try {
                            val compared = withContext(Dispatchers.IO) {
                                AndroidReferenceManager(active).previewMasterWorkbook(file)
                            }
                            masterReferencePreview = compared
                            status = "اكتملت مقارنة Master. لم يتم تغيير قاعدة البيانات بعد."
                        } catch (error: Exception) {
                            masterReferencePreview = null
                            status = error.message ?: "فشلت مقارنة Master."
                        } finally { busy = false }
                    }
                }, enabled = session != null && masterFile != null && !busy) { Text("مقارنة Master") }

                masterReferencePreview?.let { p ->
                    Text("Master الحالي: ${p.currentCount} | الملف الجديد: ${p.incomingCount}")
                    Text("إضافة: ${p.addedCodes.size} | حذف: ${p.removedCodes.size} | بدون تغيير: ${p.unchangedCount}")
                    p.addedCodes.take(6).forEach { Text("+ $it", style = MaterialTheme.typography.bodySmall) }
                    p.removedCodes.take(6).forEach { Text("− $it", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
                    Button(onClick = {
                        val active = session
                        val file = masterFile
                        if (active != null && file != null) scope.launch {
                            busy = true
                            try {
                                val committed = withContext(Dispatchers.IO) {
                                    AndroidReferenceManager(active).replaceMasterWorkbook(file, p)
                                }
                                masterReferencePreview = null
                                preview = null
                                result = null
                                status = "تم تحديث Master: إضافة ${committed.addedCodes}، حذف ${committed.removedCodes}، الإجمالي ${committed.totalCodes}. بيانات المبيعات والمتابعة والتعديلات اليدوية محفوظة."
                            } catch (error: Exception) {
                                status = error.message ?: "فشل تحديث Master؛ لم يتم اعتماد التغييرات."
                            } finally { busy = false }
                        }
                    }, enabled = session != null && !busy) { Text("تأكيد استبدال Master") }
                }

                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = { milkPicker.launch(arrayOf("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")) }, enabled = session != null && !busy) { Text("اختيار Milk") }
                    Text(milkFile?.name ?: "لم يتم اختيار ملف")
                }
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Checkbox(
                        checked = keepSavedMilk,
                        onCheckedChange = { keepSavedMilk = it; milkReferencePreview = null },
                        enabled = session != null && !busy
                    )
                    Text("الاحتفاظ بأكواد Milk المحفوظة ودمج الجديد")
                }
                Button(onClick = {
                    val active = session
                    val file = milkFile
                    if (active != null && file != null) scope.launch {
                        busy = true
                        try {
                            val compared = withContext(Dispatchers.IO) {
                                AndroidReferenceManager(active).previewMilkWorkbook(file, keepSavedMilk)
                            }
                            milkReferencePreview = compared
                            status = "اكتملت مقارنة Milk. لم يتم تغيير قاعدة البيانات بعد."
                        } catch (error: Exception) {
                            milkReferencePreview = null
                            status = error.message ?: "فشلت مقارنة Milk."
                        } finally { busy = false }
                    }
                }, enabled = session != null && milkFile != null && !busy) { Text("مقارنة Milk") }

                milkReferencePreview?.let { p ->
                    Text("Milk الحالي: ${p.currentCount} | في الملف: ${p.incomingCount}")
                    Text("إضافة: ${p.addedCodes.size} | حذف: ${p.removedCodes.size} | مشترك: ${p.unchangedCount}")
                    Button(onClick = {
                        val active = session
                        val file = milkFile
                        if (active != null && file != null) scope.launch {
                            busy = true
                            try {
                                val committed = withContext(Dispatchers.IO) {
                                    AndroidReferenceManager(active).refreshMilkWorkbook(file, p)
                                }
                                milkReferencePreview = null
                                preview = null
                                result = null
                                status = "تم تحديث Milk: الإجمالي ${committed.totalCodes}. ${if (p.preserveExisting) "تم الدمج مع القائمة المحفوظة." else "تم استبدال القائمة السابقة."}"
                            } catch (error: Exception) {
                                status = error.message ?: "فشل تحديث Milk؛ لم يتم اعتماد التغييرات."
                            } finally { busy = false }
                        }
                    }, enabled = session != null && !busy) {
                        Text(if (p.preserveExisting) "تأكيد دمج Milk" else "تأكيد استبدال Milk")
                    }
                }
            }
        }

        Card(Modifier.fillMaxWidth()) {
            Row(
                Modifier.padding(14.dp).fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                if (busy) CircularProgressIndicator()
                Text(status, style = MaterialTheme.typography.bodySmall)
            }
        }
        Spacer(Modifier.height(12.dp))
    }
}
