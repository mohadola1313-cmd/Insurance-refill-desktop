# Insurance Refill Android

Native Android client built with Kotlin and Jetpack Compose. This is an independent Android application, not a WebView wrapper around the Windows app.

## Current stage

- Native Android project using Kotlin + Jetpack Compose, Arabic-first RTL.
- Phase 2 read-only snapshot inspection is closed with the documented emulator-test waiver.
- Phase 3 implements a branch-bound app-private SQLite repository, safe snapshot bootstrap/reopen, native XLSX parsing, incremental Master/Milk reference refresh, import preview, and transactional sales import.
- The Import tab is connected to the native UI. It accepts a Desktop snapshot, Master/Milk workbooks and sales XLSX files through Android's document picker.
- Import parity covers the Desktop 2.0.8 keys, duplicate merge, older-upload rejection, invoice recalculation, milk/non-milk due-date rules, upload-time automatic completion and preservation of manual Follow Up data.
- Phase 3 CI/JVM/Robolectric validation is in progress. Emulator/device execution remains explicitly disabled by user instruction; instrumentation APK compilation is still required.
- No authentication, Google Drive transport, branch lease/lock, recovery, scanner or medical-document synchronization is enabled. No live branch database has been used.

See [Phase 3 implementation record](../docs/PHASE_3_ANDROID_LOCAL_DATA.md) for the pinned Desktop 2.0.8 source references, safety boundaries and exit criteria.
## Phase 1 — Desktop parity audit

The audited Windows reference is Desktop 2.0.8 at commit `e101bd65b0faaa746142cb020b55427fecb2ac1f`.

- [Desktop 2.0.8 functional specification and Android parity map](../docs/PHASE_1_DESKTOP_PARITY_SPEC.md)
- [Cross-platform business-rule test vectors](../docs/ANDROID_CROSS_PLATFORM_TEST_VECTORS.json)
- [Shared data and session architecture](../docs/ANDROID_SHARED_DATA_ARCHITECTURE.md)

Phase 1 is closed. Phase 2 is closed with a documented emulator-test waiver. Phase 3 is in progress on the isolated Android branch.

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
