# Insurance Refill Android

Native Android client built with Kotlin and Jetpack Compose. This is an independent Android application, not a WebView wrapper around the Windows app.

## Current stage

- Native Android project using Kotlin + Jetpack Compose, Arabic-first RTL.
- Phase 1 Desktop parity audit is closed.
- Phase 2 read-only snapshot inspection is closed with a documented emulator-test waiver.
- Phase 3 implements the local SQLite repository and Desktop 2.0.8-compatible import workflows on the isolated Android branch.

### Phase 3 capabilities

- Validates a Desktop 2.0.8 branch snapshot before creating a separate app-private SQLite copy.
- Refuses to overwrite an existing local branch database and revalidates branch ownership on writes.
- Reads XLSX sales, Master and Milk workbooks natively, including shared/inline strings, Excel date/time values and leading-zero item-code masks.
- Master is compared first, then replaced only after explicit confirmation; the comparison reports added, removed and unchanged codes.
- Milk is compared first and can merge with the saved list (default) or replace it.
- Sales import has a preview and explicit confirmation, rejects stale reference previews and older/equal upload dates, merges duplicate purchase lines, recalculates invoice due dates and generates automatic completion during import.
- Existing Follow Up fields and PurchaseLineOverrides remain preserved when sales data is imported or reference lists are refreshed.

The Import tab accepts a Desktop snapshot, Master/Milk workbooks and sales XLSX files through Android's document picker.

## Validation policy

CI may run JVM/Robolectric tests, compile the instrumentation test APK, assemble the debug APK, verify its signature/package metadata and upload artifacts.

Emulator boot, `connectedDebugAndroidTest`, and device runtime tests are intentionally disabled by the user's instruction for Phase 3. This is a documented test-scope waiver, not evidence of runtime validation. Any later real-device release gate must be separately authorized and documented.

## Out of scope for Phase 3

- Google OAuth or Google Drive transport.
- Branch leases, locks, fencing tokens, cloud recovery or multi-device synchronization.
- Scanner integration.
- Medical-document synchronization.
- Live customer or production branch databases.

No Firebase or paid backend is used. The Phase 3 Android manifest does not request the INTERNET permission; the current app is local-only.

See [Phase 3 local data and import implementation](../docs/PHASE_3_ANDROID_LOCAL_DATA.md) for the pinned Desktop 2.0.8 source references, safety boundaries and exit criteria.

## Phase 1 — Desktop parity audit

The audited Windows reference is Desktop 2.0.8. The Android compatibility pin and exact source blobs are recorded in the Phase 3 implementation document.

- [Desktop 2.0.8 functional specification and Android parity map](../docs/PHASE_1_DESKTOP_PARITY_SPEC.md)
- [Cross-platform business-rule test vectors](../docs/ANDROID_CROSS_PLATFORM_TEST_VECTORS.json)
- [Shared data and session architecture](../docs/ANDROID_SHARED_DATA_ARCHITECTURE.md)

Phase 1 is closed. Phase 2 is closed with a documented emulator-test waiver. Phase 3 local-data/import scope is closed on the isolated Android branch (final CI run #47573359016 succeeded). It has not been merged into `main` or any Desktop production branch.

## Architecture direction for later phases

- Native UI: Kotlin + Jetpack Compose.
- Local persistence: SQLite using the unchanged Desktop 2.0.8 schema; no migration is registered in Phase 3.
- Cloud transport: Google Drive API; no Firebase and no paid backend.
- One active session per branch; different branches may work concurrently.
- Startup must obtain an atomic branch lease and validate the newest cloud snapshot before enabling multi-device work.
- Normal exit must checkpoint locally, upload, read back and verify the snapshot, then release the lease.
- Idle close after 15 minutes must use the same safe-close sequence.
- Abnormal exit must enter recovery; it is not a successful sync.

Google Drive is storage, not a transactional lock manager. A Drive lock file alone is not an acceptable mutual-exclusion implementation. The coordinator and fencing protocol must pass concurrent-client tests before branch sessions are enabled.

## Build

Open the `android` directory in Android Studio with JDK 17 and Android SDK 35 installed.


## Phase 4 and 5 — Google Drive and branch sessions (in progress)

The Android branch now includes:
- Google Identity Services authorization UI in Settings, requesting Drive access and checking the signed-in account through Drive `about.get`.
- A Drive v3 REST transport for immutable branch snapshot upload and bounded download.
- SHA-256 and byte-size verification for downloaded snapshot packages.
- An Apps Script branch coordinator with atomic `LockService` acquisition, monotonic fencing tokens, heartbeat, dirty-session tracking, version-checked snapshot commit, recovery decisions and safe release.
- Android coordinator client and a cloud-session orchestration service that validates the latest snapshot before opening the local branch database.
- A SQLite checkpoint/export path and a retained recovery-copy restore path.
- Node protocol tests and Robolectric tests for snapshot export/restore.

### Required external setup

The coordinator source is in `coordinator/`. Follow [the deployment guide](../coordinator/README.md), configure the Admin-owned per-branch Drive folders and allowlist, link the Apps Script project and Android OAuth client to the same standard Google Cloud project, enable the Apps Script API, deploy an API Executable, and configure the Android OAuth package/signing SHA-1. Supply its deployment ID to Gradle using `-PbranchCoordinatorDeploymentId=...`.

The live coordinator is not deployed by CI. No OAuth client registration, Apps Script deployment, Drive permission grant or live cloud account has been configured from this repository workflow. See [the Google Cloud, OAuth and Drive setup checklist](../docs/GOOGLE_DRIVE_ANDROID_SETUP.md) for the external administrator steps and two-device acceptance gate.

### Important activation gate

The cloud-session service is implemented as a data-layer orchestration component, but the existing Import/Explore workflows are not yet gated behind a live acquired lease, and every mutating UI action has not yet been wired to call `markDirty` before writing. Therefore the app must remain in local-only mode until those workflow hooks, real Drive credentials and a deployed coordinator are configured and validated. Do not treat the Settings authorization check as permission to use a branch session.

No emulator boot, `connectedDebugAndroidTest`, or device runtime test is permitted. CI may run JVM/Robolectric tests, coordinator protocol tests, APK assembly, signature verification and instrumentation APK compilation only.
