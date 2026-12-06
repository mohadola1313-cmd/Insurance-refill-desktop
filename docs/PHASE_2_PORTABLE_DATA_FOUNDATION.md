# Phase 2 — Portable Data Foundation

Status: CLOSED WITH DOCUMENTED EMULATOR WAIVER (2026-12-05). This closure is limited to the read-only portable data foundation. It does not authorize live writes, Google Drive synchronization, branch sessions, or recovery.

## Compatibility baseline

- Windows Desktop baseline: 2.0.7 (`2.0.7-google-drive`).
- Snapshot package format: 1.
- Business-rule contract: 1.0.0.
- Desktop SQLite `PRAGMA user_version`: 0.
- Android application: Kotlin / Jetpack Compose, package `com.insurancerefill.android`.
- Android branch: `feature/android-native-foundation`.

The baseline is pinned to the Desktop 2.0.7 source in this repository branch. It is not inferred from the current production `main` branch.

## Portable schema contract

The Android contract mirrors the canonical `Database.InitializeAsync` schema and its additive `EnsureColumnAsync` upgrades. Required tables:

- Users, MasterCodes, MilkCodes
- PurchaseLines, PurchaseLineOverrides
- ImportRuns, MasterRefreshRuns, MilkRefreshRuns
- FollowUp, LegacyFollowUpRows, LegacyMigrationRuns
- SavedPrescriptions, SavedPrescriptionLines
- CentralReferenceState
- BranchDriveBackupState, BranchCloudSnapshotState
- BranchSnapshotMetadata

`MedicalDocuments` and `MedicalDocumentSyncQueue` are optional, paired tables created lazily by `MedicalDocumentsService.InitializeAsync`. If either exists, both must exist and their branch/document ownership must be validated.

No automatic migration is registered. This is deliberate: the current Desktop schema already matches the portable contract, and the Android inspector is read-only. A future schema change must have an explicit one-version-at-a-time migration and tests against Desktop-generated fixtures before any write path is enabled.

## Read-only snapshot inspection

`DesktopSnapshotInspector` opens SQLite using `OPEN_READONLY` and checks:

1. SQLite `integrity_check`.
2. Required tables and required columns.
3. Snapshot metadata format version and expected branch.
4. Branch isolation in PurchaseLines, FollowUp, LegacyFollowUpRows and SavedPrescriptions.
5. Empty Users table in a branch snapshot.
6. No orphan PurchaseLineOverrides or SavedPrescriptionLines.
7. Branch isolation for branch-scoped snapshot/backup metadata.
8. Paired medical-document tables, document branch ownership and queue references.

The result always has `canWrite=false`. This inspector is not connected to Drive, import, or a live branch workflow.

## Desktop-generated test fixtures

CI builds synthetic, non-customer test data by calling the actual Desktop 2.0.7 `Database`, `MedicalDocumentsService` and `BranchCloudSnapshotService` implementations.

Two compressed fixtures are generated on each Android CI run:

- A clean P0661 branch snapshot.
- A negative fixture containing a medical document from another branch.

The generator verifies the package SHA-256 against the hash returned by the Desktop snapshot service. Fixtures are expanded into Android instrumentation assets and the compressed packages plus their SHA-256 files are uploaded as short-lived CI artifacts.

These are genuine Desktop-service-generated SQLite snapshots, but they contain synthetic test records, not a copy of a user's operational database.

## Test coverage

- Shared cross-platform business-rule vectors: 10 checks (purchase/invoice keys, duplicate merge, due-date boundaries, automatic completion, status and due-date precedence, Follow Up contract and invoice aggregation).
- Portable schema contract JVM tests: 5 checks.
- Android SQLite instrumentation tests: 11 scenarios are implemented and the instrumentation APK compiles successfully. They were NOT executed on an emulator because the user explicitly waived emulator testing for Phase 2 closure. Do not report these 11 scenarios as runtime-passed.
- CI runs Android JVM unit tests and compiles the Android instrumentation test APK on normal pushes. The latest Android CI run (47559583434) passed these steps; APK signing and metadata verification also passed.
- Emulator execution is waived for this Phase 2 closure at the user's explicit direction. The attempted API 34 run (47559583440) failed before test execution because the hosted runner could not boot emulator-5554 (ADB reported device not found). This is an infrastructure failure, not a test pass or evidence of an application defect.

## Safety gates and known limitations

- No live customer database has been opened or changed.
- No Android snapshot write, schema migration, Google Drive OAuth, Drive upload/download, branch lock, or recovery workflow is enabled.
- Desktop snapshot sanitization currently does not remove the optional medical-document tables. Android therefore rejects a snapshot containing rows from another branch. This is a fail-closed safety gate, not a fix to Desktop. Do not enable cross-device snapshot sync until the sanitization/compatibility path is resolved and tested.
- Google Drive is not an atomic lock manager. Branch mutual exclusion and fencing remain later-phase work and must be proven independently before multi-device write access.
- Emulator runtime coverage remains outstanding by explicit waiver. A future release candidate should execute the 11 instrumentation scenarios on API 34 and be tested on the target physical device before production use.

## Exit criteria

1. Shared business-rule vectors pass.
2. Schema contract and read-only inspector tests pass.
3. Desktop-generated clean snapshot is accepted and the medical-leak snapshot is rejected.
4. WAIVED for this Phase 2 checkpoint by explicit user instruction: no API 34 emulator execution is required for closure. The 11 instrumentation scenarios are implemented/compiled only; runtime results remain unknown.
5. Debug APK builds, signature verifies, package/version metadata is recorded, and APK SHA-256 is uploaded.
6. No live write or synchronization capability is enabled as part of this phase.


## Phase 2 closure record — 2026-12-05

The user explicitly instructed that Phase 2 be completed without emulator testing. This checkpoint is therefore closed as a **read-only portable data foundation with an emulator-test waiver**, not as a fully runtime-validated Android release.

Verified evidence:
- Android CI run: https://github.com/mohadola1313-cmd/Insurance-refill-desktop/actions/runs/47559583434 — success.
- JVM unit-test task: `testDebugUnitTest` — BUILD SUCCESSFUL.
- Shared business-rule vector validation and Desktop 2.0.7 synthetic fixture generation — completed in the successful CI job.
- Instrumentation APK compilation — BUILD SUCCESSFUL; runtime execution not performed.
- Debug APK: package `com.insurancerefill.android`, version `0.1.0`, versionCode `1`; APK signature v2 verified.
- APK SHA-256: `992f58f3bacc00c0c55e23ab2ae341c4f19871da23a6362628895cfacde36b85`.
- Emulator attempt: https://github.com/mohadola1313-cmd/Insurance-refill-desktop/actions/runs/47559583440 — failed during emulator boot; no instrumentation test result was produced.

Scope remains unchanged: no live customer database was opened or modified; no Android write path, migration, Drive sync, branch lock, or recovery feature was enabled.
