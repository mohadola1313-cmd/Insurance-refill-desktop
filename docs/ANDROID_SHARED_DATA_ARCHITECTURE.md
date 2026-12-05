# Android and Windows Shared Data Architecture

Status: design baseline only. No production sync or session-lock code is implemented here.

## Product boundary

- Android is a fully native Kotlin/Jetpack Compose application. It must not embed the desktop UI or host the desktop website in a WebView.
- Windows Desktop 2.0.7 remains untouched by this Android work.
- Android work is isolated on feature/android-native-foundation.
- No Firebase and no paid backend are permitted by the current product direction.

## Confirmed operating policy

1. A branch may have only one active application session across all users and devices.
2. Different branches may work at the same time.
3. A new session must obtain the branch lock and download/validate the latest cloud snapshot before enabling work.
4. Local changes are persisted during the session.
5. A normal close must checkpoint the local database, upload a new cloud snapshot, read it back and verify its hash, then release the branch lock.
6. End a session after 15 minutes without user activity, using the same safe close procedure.
7. An abnormal exit must not be treated as a successful upload. Recovery must inspect the last verified cloud snapshot and local recovery package before granting the next session.

## Data compatibility

The current Windows Core uses Microsoft.Data.Sqlite and a SQLite schema with branch-scoped data tables. Android should initially use Android's native SQLite APIs (or a carefully selected SQLite wrapper) against the same portable SQLite file format and a versioned schema contract. Do not assume that using Room automatically makes the database byte-for-byte or schema-compatible: Room metadata and migrations must be deliberately controlled if Room is selected.

The current desktop cloud snapshot is a compressed SQLite database package, with SHA-256 verification and branch sanitization. Android compatibility must be proven using real snapshot fixtures and schema migration tests before any live branch database is opened.

Business rules must have shared test vectors covering at least:
- PurchaseLineKey and InvoiceKey identity.
- Duplicate purchase-line merge behavior.
- Milk and non-milk due-date calculations.
- Automatic completion rules.
- Auto / Modified / Effective status precedence.
- Follow-up and saved-prescription preservation.

## Session-lock safety constraint

Google Drive is a file store, not a transactional lock service. Two clients can race to create or replace a lock file; a filename convention or a last-writer-wins metadata update alone is not a safe mutual-exclusion guarantee.

Before implementing the branch lock, prove an atomic acquisition protocol under concurrent tests. If Drive alone cannot provide that guarantee, keep the no-paid-backend constraint and evaluate a small Google Apps Script coordinator using LockService as the atomic lock broker, with Drive continuing to store the database snapshots. Do not silently claim that a Drive lock file guarantees one active session.

The lock protocol must include:
- Branch ID, unique Session ID, Device ID, lease expiry, heartbeat and monotonically increasing fencing token.
- Server/coordinator time rather than trusting device clocks.
- A bounded heartbeat interval and recovery policy.
- Fencing checks on every upload/promotion so a stale session cannot overwrite a newer session.
- Lock release only after cloud read-back verification.
- Safe recovery when a client crashes during upload or after upload but before lock release.

## Android delivery phases

1. Native shell and design system.
2. Shared schema and business-rule compatibility tests.
3. Local SQLite repository and import/export.
4. Google OAuth and Drive transport.
5. Branch session coordinator and recovery.
6. Native feature screens and workflows.
7. Cross-platform integration tests against Windows-generated snapshots.
8. Controlled pilot only after Desktop 2.0.7 testing is complete.

## Current implementation status

Only the Android Gradle project skeleton, Arabic-first Compose dashboard shell and this design contract exist. Authentication, persistence, Drive synchronization, branch locks, import workflows and production features are not implemented or tested yet.
