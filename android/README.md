# Insurance Refill Android

Native Android client built with Kotlin and Jetpack Compose. This is an independent Android application, not a WebView wrapper around the Windows app.

## Current stage

- Native Android project skeleton.
- Arabic-first RTL dashboard shell and Material 3 bottom navigation.
- Explore, Follow-up and Settings are placeholders.
- No production authentication, SQLite persistence, Google Drive integration, branch-session lock, import, scanner or production workflow is connected yet.

## Phase 1 — Desktop parity audit

The audited Windows reference is Desktop 2.0.7 at commit `e101bd65b0faaa746142cb020b55427fecb2ac1f`.

- [Desktop 2.0.7 functional specification and Android parity map](../docs/PHASE_1_DESKTOP_PARITY_SPEC.md)
- [Cross-platform business-rule test vectors](../docs/ANDROID_CROSS_PLATFORM_TEST_VECTORS.json)
- [Shared data and session architecture](../docs/ANDROID_SHARED_DATA_ARCHITECTURE.md)

Phase 1 is not formally closed until its remaining acceptance items are resolved, especially medical-document branch isolation, portable schema/snapshot fixtures, and the destructive whole-branch deletion policy.

## Architecture direction

- Native UI: Kotlin + Jetpack Compose.
- Local persistence: SQLite/Room only after schema compatibility is deliberately proven.
- Cloud transport: Google Drive API; no Firebase and no paid backend.
- One active session per branch; different branches may work concurrently.
- Startup must obtain an atomic branch lease and validate the newest cloud snapshot before enabling work.
- Normal exit must checkpoint locally, upload, read back and verify the snapshot, then release the lease.
- Idle close after 15 minutes must use the same safe-close sequence.
- Abnormal exit must enter recovery; it is not a successful sync.

Google Drive is storage, not a transactional lock manager. A Drive lock file alone is not an acceptable mutual-exclusion implementation. The coordinator and fencing protocol must pass concurrent-client tests before branch sessions are enabled.

## Build and test policy

Every push builds the APK, verifies its signature/package metadata and uploads the artifact. Emulator boot/install is not part of every push because the hosted emulator runner has repeatedly failed to expose `emulator-5554`; this infrastructure failure must not block routine development.

Run emulator checks only at planned release gates or when a change specifically needs emulator validation. Before Beta 1, perform a real-device install and workflow smoke test on the Samsung Note 20 Ultra (Android 13), then record the APK version, SHA-256 and test results.

## Build

Open the `android` directory in Android Studio with JDK 17 and Android SDK 35 installed.
