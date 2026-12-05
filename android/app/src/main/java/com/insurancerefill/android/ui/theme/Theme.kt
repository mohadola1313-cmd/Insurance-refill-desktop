package com.insurancerefill.android.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

private val LightColors = lightColorScheme(
    primary = Color(0xFF145C55),
    onPrimary = Color.White,
    primaryContainer = Color(0xFFD8F0EA),
    onPrimaryContainer = Color(0xFF073B36),
    secondary = Color(0xFF4E6478),
    background = Color(0xFFF6F8F7),
    surface = Color(0xFFFFFFFF),
    surfaceVariant = Color(0xFFE9EFED)
)
private val DarkColors = darkColorScheme(
    primary = Color(0xFF80D5C7),
    primaryContainer = Color(0xFF164B44),
    secondary = Color(0xFFB8C9D9)
)
@Composable
fun InsuranceRefillTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = LightColors, content = content)
}
