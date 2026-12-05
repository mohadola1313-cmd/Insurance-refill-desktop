# Android and Windows Shared Data Architecture

Status: design baseline; implementation is not yet connected.  
Desktop reference: 2.0.7, commit `e101bd65b0faaa746142cb020b55427fecb2ac1f`.

## Product boundary

- Android is a fully native Kotlin/Jetpack Compose application. It must not embed the desktop UI or host the desktop website in a WebView.
- Windows Desktop 2.0.7 remains untouched by this Android work.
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

The current Desktop cloud snapshot is a gzip-compressed SQLite database package with SHA-256 verification and branch sanitization. Android compatibility must be proven using real Desktop-generated snapshot fixtures and schema migration tests before any live branch database is opened.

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

## Snapshot security blocker

The Desktop 2.0.7 snapshot sanitizer/validator does not currently include the optional `MedicalDocuments` and `MedicalDocumentSyncQueue` tables created by the medical-document service. Android cloud synchronization must remain disabled until a test proves that a branch snapshot contains no medical-document rows belonging to another branch.

## Delivery phases

1. Desktop parity audit and acceptance (current Phase 1).
2. Portable schema, migrations, real snapshot fixtures and cross-platform tests.
3. Local SQLite repository and import engine.
4. Google OAuth and Drive transport.
5. Atomic branch session coordinator and recovery.
6. Native feature screens and workflows.
7. Cross-platform integration tests against Windows-generated snapshots.
8. Controlled pilot only after Desktop 2.0.7 compatibility and security tests pass.

## Current implementation status

Only the Android Gradle project skeleton, Arabic-first Compose dashboard shell and bottom navigation exist. Authentication, persistence, Drive synchronization, branch locks, import workflows and production features are not implemented or tested.
