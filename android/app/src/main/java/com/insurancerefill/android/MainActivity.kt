package com.insurancerefill.android

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.AssignmentTurnedIn
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.UploadFile
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.input.pointer.pointerInput
import com.insurancerefill.android.ui.theme.InsuranceRefillTheme
import com.insurancerefill.android.data.BranchCloudReleaseException
import com.insurancerefill.android.data.BranchCloudSyncException
import com.insurancerefill.android.data.GoogleDriveRestClient
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            InsuranceRefillTheme {
                CompositionLocalProvider(LocalLayoutDirection provides LayoutDirection.Rtl) {
                    InsuranceRefillApp()
                }
            }
        }
    }
}

private data class NavDestination(val label: String, val icon: ImageVector)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun InsuranceRefillApp() {
    val destinations = listOf(
        NavDestination("الرئيسية", Icons.Default.Home),
        NavDestination("استيراد", Icons.Default.UploadFile),
        NavDestination("استكشاف", Icons.Default.Search),
        NavDestination("المتابعة", Icons.Default.AssignmentTurnedIn),
        NavDestination("الإعدادات", Icons.Default.Settings)
    )
    var selected by remember { mutableIntStateOf(0) }

    // Maintain the distributed lease while the user is active. After 15 minutes
    // without pointer activity, checkpoint/upload/release is attempted automatically.
    LaunchedEffect(Unit) {
        while (true) {
            delay(25_000)
            val active = BranchCloudSessionRegistry.activeSession
            val manager = BranchCloudSessionRegistry.manager
            if (active != null && manager != null) {
                val idleFor = System.currentTimeMillis() - BranchCloudSessionRegistry.lastActivityAtMillis
                if (idleFor >= 15 * 60 * 1000L) {
                    var closing = active
                    try {
                        if (closing.dirty) {
                            val email = withContext(Dispatchers.IO) {
                                GoogleDriveRestClient().getAccountEmail(closing.accessToken)
                            }
                            closing = withContext(Dispatchers.IO) { manager.uploadAndCommit(closing, email) }
                            BranchCloudSessionRegistry.update(closing)
                        }
                        withContext(Dispatchers.IO) { manager.release(closing) }
                        BranchCloudSessionRegistry.clear()
                    } catch (error: Exception) {
                        if (error is BranchCloudSyncException && error.reopenedLocalSession != null) {
                            BranchCloudSessionRegistry.update(closing.copy(localSession = error.reopenedLocalSession, dirty = true))
                        } else if (error is BranchCloudReleaseException && error.reopenedLocalSession != null) {
                            BranchCloudSessionRegistry.update(closing.copy(localSession = error.reopenedLocalSession))
                        }
                        BranchCloudSessionRegistry.setLeaseHealth(false)
                    }
                } else {
                    try {
                        withContext(Dispatchers.IO) { manager.heartbeat(active) }
                        BranchCloudSessionRegistry.setLeaseHealth(true)
                    } catch (_: Exception) {
                        BranchCloudSessionRegistry.setLeaseHealth(false)
                    }
                }
            }
        }
    }

    Scaffold(
        modifier = Modifier.pointerInput(Unit) {
            awaitPointerEventScope {
                while (true) {
                    awaitPointerEvent()
                    BranchCloudSessionRegistry.touch()
                }
            }
        },
        topBar = {
            TopAppBar(title = {
                Column {
                    Text("Insurance Refill", fontWeight = FontWeight.Bold)
                    Text(
                        "بوابة إدارة إعادة صرف التأمين",
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            })
        },
        bottomBar = {
            NavigationBar {
                destinations.forEachIndexed { index, destination ->
                    NavigationBarItem(
                        selected = selected == index,
                        onClick = { selected = index },
                        icon = { Icon(destination.icon, contentDescription = null) },
                        label = { Text(destination.label) }
                    )
                }
            }
        }
    ) { innerPadding ->
        when (selected) {
            0 -> DashboardScreen(Modifier.padding(innerPadding))
            1 -> LocalImportScreen(Modifier.padding(innerPadding))
            4 -> DriveSetupScreen(Modifier.padding(innerPadding))
            else -> PlaceholderScreen(destinations[selected].label, Modifier.padding(innerPadding))
        }
    }
}

@Composable
private fun DashboardScreen(modifier: Modifier = Modifier) {
    LazyColumn(
        modifier = modifier.fillMaxSize(),
        contentPadding = PaddingValues(20.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp)
    ) {
        item {
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("مرحبًا بك", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold)
                Text("ملخص العمل اليومي", style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
        item {
            Card(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(22.dp),
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer)
            ) {
                Column(Modifier.padding(20.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("حالة الاتصال", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        val active = BranchCloudSessionRegistry.activeSession
                        Surface(
                            modifier = Modifier.size(10.dp),
                            shape = RoundedCornerShape(50),
                            color = if (active != null && BranchCloudSessionRegistry.leaseHealthy)
                                MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.error
                        ) {}
                        Text(
                            when {
                                active == null -> "لا توجد جلسة فرع نشطة"
                                !BranchCloudSessionRegistry.leaseHealthy -> "الاتصال بالمنسق غير مؤكد — الكتابة متوقفة"
                                active.dirty -> "الفرع ${active.branch} — تغييرات محلية تحتاج إلى رفع"
                                else -> "الفرع ${active.branch} — الجلسة متصلة والبيانات متزامنة"
                            },
                            style = MaterialTheme.typography.bodyMedium
                        )
                    }
                    Text(
                        if (BranchCloudSessionRegistry.activeSession == null)
                            "ابدأ جلسة الفرع من الإعدادات قبل فتح بياناته أو تعديلها."
                        else
                            "يتم تجديد قفل الفرع دوريًا، ولا تُرفع التغييرات إلا بعد التحقق من Snapshot واعتمادها.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onPrimaryContainer
                    )
                }
            }
        }
        item {
            Text("مساحة العمل", style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
        }
        item {
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                MetricCard("معاملات اليوم", "—", Modifier.weight(1f))
                MetricCard("تحتاج متابعة", "—", Modifier.weight(1f))
            }
        }
        item {
            Card(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(20.dp),
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant)
            ) {
                Column(Modifier.padding(18.dp)) {
                    Text("الخطوة التالية", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                    Spacer(Modifier.height(6.dp))
                    Text(
                        "استيراد المبيعات وتحديث ملفات Master وMilk متاحان. شاشتا Explore وFollow Up ستدخلان بعد استكمال تكامل البيانات والعرض.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        }
    }
}

@Composable
private fun MetricCard(title: String, value: String, modifier: Modifier = Modifier) {
    Card(modifier = modifier, shape = RoundedCornerShape(18.dp)) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(title, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(value, style = MaterialTheme.typography.headlineLarge, fontWeight = FontWeight.Bold)
        }
    }
}

@Composable
private fun PlaceholderScreen(title: String, modifier: Modifier = Modifier) {
    Column(
        modifier = modifier.fillMaxSize().padding(24.dp),
        verticalArrangement = Arrangement.Center,
        horizontalAlignment = Alignment.CenterHorizontally
    ) {
        Text(title, style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold)
        Spacer(Modifier.height(8.dp))
        Text("هذه الشاشة ضمن مراحل البناء.", color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}
