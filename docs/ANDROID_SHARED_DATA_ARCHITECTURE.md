# Android and Windows Shared Data Architecture

Status: Phases 1–3 closed; Phases 4–5 cloud transport and branch session implementation in progress.  
Desktop compatibility reference: 2.0.8, pinned to `fix/cloud-restore-orphan-purchase-line-overrides` commit `3f97220ce940808d8f4f33dd31481fef38655657`. See [Phase 3 source pin](PHASE_3_ANDROID_LOCAL_DATA.md).

## Product boundary

- Android is a fully native Kotlin/Jetpack Compose application. It must not embed the desktop UI or host the desktop website in a WebView.
- Windows Desktop production and experimental branches remain untouched by this Android work. Desktop 2.0.8 source is used as the compatibility and synthetic-fixture reference.
- Android work is isolated on `feature/android-native-foundation`.
- No Firebase and no paid backend are permitted by the current product direction.
- Detailed Desktop behavior and parity inventory: [Phase 1 specification](PHASE_1_DESKTOP_PARITY_SPEC.md).
- Executable cross-platform rule vectors: [test vector JSON](ANDROID_CROSS_PLATFORM_TEST_VECTORS.json).

## Confirmed operating policy

1. A branch may have only one active application session across all users and devices.
2. Different branches may work at the same time.
3. A new session must obtain the branch lock and download/validate the latest cloud snapshot before enabling work.
4. Local changes are persisted during the session.
5. A normal close must checkpoint the local database, upload a new cloud snapshot, read it back and verify its hash, then release the branch lock.
6. End a session after 15 minutes without user activity, using the same safe close procedure.
7. An abnormal exit must not be treated as a successful upload. Recovery must inspect the last verified cloud snapshot and local recovery package before granting the next session.

## Data compatibility

The Windows Core uses Microsoft.Data.Sqlite and a branch-scoped SQLite database. Android must read and write the same portable SQLite file format and a deliberately versioned schema contract. Do not assume Room metadata or migrations are byte-compatible automatically.

The pinned Desktop 2.0.8 cloud snapshot is a gzip-compressed SQLite database package with SHA-256 verification and branch sanitization. Phase 3 CI generates sanitized synthetic 2.0.8 fixtures through the pinned Desktop services and validates them with the Android inspector. No live branch database is opened.

Business-rule test vectors cover:
- PurchaseLineKey and InvoiceKey identity.
- Duplicate purchase-line merge behavior.
- Milk and non-Milk due-date calculations.
- Automatic completion.
- Auto / Modified / Effective status precedence.
- Effective due-date precedence.
- Invoice aggregation.
- Follow Up reset semantics.

## Session-lock safety constraint

Google Drive is a file store, not a transactional lock service. Two clients can race to create or replace a lock file; a filename convention or last-writer-wins metadata update alone is not a safe mutual-exclusion guarantee.

Before implementing the branch lock, prove an atomic acquisition protocol under concurrent tests. If Drive alone cannot provide that guarantee, keep the no-paid-backend constraint and evaluate a small Google Apps Script coordinator using LockService as the atomic lock broker, with Drive continuing to store the database snapshots.

The lock protocol must include:
- Branch ID, unique Session ID, Device ID, lease expiry, heartbeat and monotonically increasing fencing token.
- Server/coordinator time rather than trusting device clocks.
- Bounded heartbeat interval and recovery policy.
- Fencing checks on every upload/promotion so a stale session cannot overwrite a newer session.
- Lock release only after cloud read-back verification.
- Safe recovery when a client crashes during upload or after upload but before lock release.

## Snapshot security gate

The Android fixture generator exposed that the first medical-document isolation patch still allowed a foreign-branch row into the compressed snapshot. PR #9 corrected the Desktop path on `feature/google-drive-only-no-firebase`:

- Branch comparisons are normalized (trimmed and case-insensitive).
- The medical tables must exist as a pair or snapshot creation fails.
- Queue rows must resolve to documents owned by the requested branch.
- The sanitizer verifies zero foreign medical rows and queue orphans before packaging.
- The sanitization transaction is disposed before WAL checkpointing; a busy checkpoint or failure to switch to DELETE journal mode aborts packaging.

PR #9 was merged as `30a996a81877403907159335abb3a2aa14f8142a`. Its full Desktop restore/build/Core-test CI passed. Android's synthetic Desktop fixture generator now passes its post-sanitization check on the Android branch. Android cloud synchronization remains disabled until the complete Android compatibility suite passes and cross-device file-path behavior is separately validated.

## Delivery phases

1. Desktop parity audit and acceptance (current Phase 1).
2. Portable schema, migrations, real snapshot fixtures and cross-platform tests.
3. Local SQLite repository and import engine.
4. Google OAuth and Drive transport.
5. Atomic branch session coordinator and recovery.
6. Native feature screens and workflows.
7. Cross-platform integration tests against Windows-generated snapshots.
8. Controlled pilot only after Desktop 2.0.8 compatibility and security tests pass and the later cloud/session phases are complete.

## Current implementation status

The Android app has a native Compose shell, read-only Desktop snapshot inspector, branch-bound app-private SQLite repository, raw/gzip Desktop snapshot preparation, bounded streaming XLSX parser, Desktop 2.0.8-compatible Master compare-then-replace and Milk merge-or-replace workflows, and a transactional sales import engine. Phases 1–3 are closed with successful CI. Phase 4 now includes Google Identity authorization UI and Drive v3 immutable snapshot transport. Phase 5 now includes an Apps Script LockService coordinator, monotonic fencing, lease heartbeats, recovery decisions, verified snapshot commits, local checkpoint/export and retained recovery-copy restore. The Android session manager and Settings screen are connected, and local reference writes are gated by the acquired cloud lease when a coordinator URL is configured. Full Explore/Follow Up/medical/scanner workflows are not implemented, and not every future write path is yet guarded. Live OAuth/Apps Script/Drive configuration and two-device integration remain external release gates. Emulator and device runtime tests are intentionally not run.


## Phase 2 implementation checkpoint — read-only SQLite foundation

The Android branch now contains:

- `PortableSchemaContract`: pins the Desktop 2.0.8 / snapshot format 1 / business-rule contract 1.0.0 baseline and lists required tables and columns.
- `DesktopSnapshotInspector`: opens a candidate database with Android SQLite in read-only mode; checks SQLite integrity, required schema, snapshot format/branch metadata, branch-owned rows, user-table exclusion, purchase-line override ownership, saved-prescription line ownership, and optional medical-document table pairing and branch isolation.
- A migration registry type that only accepts one-version-at-a-time migrations. It is intentionally empty until a reviewed migration is specified.
- JVM unit tests for the portable contract and a CI step that runs `testDebugUnitTest` before assembling the APK.

Safety boundary for this checkpoint:

- The inspector never writes to the candidate database.
- `canWrite` is always false.
- No automatic schema migration is performed.
- A snapshot missing required schema or failing isolation is rejected.
- Medical-document sync remains disabled; if the optional medical tables are present, both must be present and branch isolation must pass.
- This inspector is not yet wired to Drive or to live branch workflows. No live branch data has been opened or modified.

Phase 2's read-only gate was subsequently completed with Desktop-generated fixtures, Robolectric inspector coverage, instrumentation APK compilation and two-branch medical-document isolation checks. The actual device/emulator runtime waiver remains documented.

## Phase 2 checkpoint — Desktop-generated SQLite fixture and isolation gates

Historical Phase 2 note: the experimental branch at that checkpoint declared AssemblyVersion and FileVersion 2.0.7.0. Phase 3 supersedes that checkpoint and pins the actual compatibility reference to the Desktop 2.0.8 fix branch documented in PHASE_3_ANDROID_LOCAL_DATA.md. The canonical table creation and legacy column additions remain in src/InsuranceRefill.Core/Database.cs.

A synthetic fixture generator now calls the actual Desktop Database.InitializeAsync and BranchCloudSnapshotService.CreateSnapshotPackageAsync methods. It creates test-only records (no real customer data), runs the same Desktop snapshot sanitizer and gzip packaging code, and emits a SHA-256 file. CI decompresses the package and passes the resulting SQLite database to the Android DesktopSnapshotInspector tests.

The Android inspector additionally rejects cross-branch rows in BranchDriveBackupState and BranchCloudSnapshotState when those tables exist. These tables are not needed by the read-only data viewer, but their branch identifiers and Drive metadata must not leak across branch snapshots.

### Medical-document isolation finding and correction

The first Android fixture run demonstrated that a P0661 Desktop snapshot still contained a P0806 medical document. The Android-side fixture generator now asserts that the real Desktop sanitizer has removed every foreign-branch row before it creates a deliberately tampered package.

PR #9 corrected the sanitizer and was merged into `feature/google-drive-only-no-firebase`. Its PR CI passed full Desktop restore, Release build and Core tests. The post-merge Desktop build also passed restore/build/Core tests; installer packaging was still running at the last check. No release was published: the manual-only pre-release and public release steps were skipped on the push event.

The Android branch carries the same verified `BranchCloudSnapshotService` implementation for its synthetic fixture generator. At the historical Phase 2 checkpoint, CI generated three Desktop 2.0.7 packages. The current Phase 3 workflow instead generates the same clean/tampered fixture set from the pinned Desktop 2.0.8 services:
- A clean P0661 branch snapshot without optional medical tables.
- A clean P0661 snapshot containing only P0661 medical documents and queue rows.
- A deliberately tampered package with a P0806 medical document and queue row, which Android must reject.

The generator verifies that Desktop sanitization removes the foreign medical row before it creates the tampered package. This check passed in the Android CI run.

### Phase 2 — portable read-only foundation checkpoint

The latest Android CI run completed successfully:
- Shared Desktop/Android business-rule vectors: 10/10.
- JVM unit suite: passed, including the contract tests and Robolectric SQLite inspector tests.
- Real Desktop-generated clean snapshot: accepted read-only, and the source file hash remained unchanged.
- Real Desktop-generated clean medical snapshot: accepted read-only, and the source file hash remained unchanged.
- Deliberately tampered medical snapshot: rejected.
- Unsupported non-zero SQLite `user_version`: rejected.
- Android SQLite instrumentation test APK: compiled successfully.
- Debug APK: assembled; APK v2 signature verified; package metadata and SHA-256 recorded.
- Emulator execution: skipped by the workflow policy; no claim of a device/emulator runtime test is made.

No Android migration is registered. This is deliberate: the pinned Desktop 2.0.8 schema uses SQLite `user_version=0`, and Android has not introduced a schema change. The inspector rejects non-zero versions until an explicit, reviewed migration exists. The source candidate remains read-only; only the separately validated app-private copy is opened writable in Phase 3.

### What remains outside Phase 2

- Android local write repository and import engine (Phase 3).
- Google OAuth and Drive transport.
- Atomic branch session coordinator, fencing and crash recovery.
- Real-device smoke test on the Samsung Note 20 Ultra before Beta 1.
- Medical-document file-path portability and cross-device synchronization.
- No live branch data has been opened or modified.\n\n## Phase 3 implementation checkpoint — local repository foundation\n\nThe current Phase 3 implementation and exit criteria are tracked in [PHASE_3_ANDROID_LOCAL_DATA.md](PHASE_3_ANDROID_LOCAL_DATA.md). The local repository and import workflow are connected to the native Import screen, but not to Drive or multi-device branch sessions. Bootstrap accepts only a validated explicitly selected snapshot file; the source file is never modified. No live branch data has been opened.\n