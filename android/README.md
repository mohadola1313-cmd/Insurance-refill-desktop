# Insurance Refill Android

Native Android client built with Kotlin and Jetpack Compose. This is an independent Android application, not a WebView wrapper around the Windows app.

## Current stage

- Native Android project skeleton.
- Arabic-first RTL dashboard shell.
- Material 3 foundation and bottom navigation.
- No production authentication, SQLite persistence, Google Drive integration, or branch-session lock is connected yet.

## Architecture direction

- Native UI: Kotlin + Jetpack Compose.
- Local persistence: SQLite/Room, with a schema and portable snapshot contract compatible with Windows.
- Cloud transport: Google Drive API; no Firebase and no paid backend.
- Session policy: one active session per branch; different branches may work concurrently.
- Startup: acquire the branch lock, fetch and validate the newest cloud snapshot, then enable the workspace.
- Exit: persist locally, upload and verify the latest snapshot, then release the branch lock.
- Idle: end the session after 15 minutes without user activity, following the same safe-save sequence.
- Recovery: an interrupted session must be reconciled before a new session is granted.

## Compatibility rule

The Android app must not independently redefine refill calculations, purchase-line identity, invoice grouping, or follow-up status rules. Those rules must be extracted into a versioned cross-platform contract and validated with shared test vectors against Windows before production data is touched.

## Build

Open the android directory in Android Studio with JDK 17 and Android SDK 35 installed.
