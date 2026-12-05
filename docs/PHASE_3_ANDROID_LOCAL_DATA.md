# Phase 3 — Android Local SQLite Repository and Import Engine

Status: IN PROGRESS — native XLSX reader, incremental reference refresh, transactional import engine and parity tests are implemented; CI validation and remaining hardening are in progress.
Branch: `feature/android-native-foundation`
Desktop compatibility baseline: 2.0.8 / snapshot format 1 / business-rule contract 1.0.0. The 2.0.8 cloud-restore override-collision fix does not alter the SQLite schema; Database.cs is byte-identical between the Desktop experimental branch and the 2.0.8 fix branch.

## Scope

Phase 3 implements the native Android local-data layer and the sales import engine. It does not implement Google OAuth, Google Drive transport, branch-session coordination, cloud recovery, or production UI workflows; those remain later phases.

## Safety invariants

1. Only a snapshot accepted by `DesktopSnapshotInspector` for the requested branch may be used to bootstrap a local database.
2. The source snapshot is never opened writable and must remain byte-for-byte unchanged.
3. Bootstrap creates a separate app-private SQLite copy. It never overwrites an existing local branch database.
4. A local database session is permanently bound to one normalized branch ID.
5. Every write is transactional and checks branch ownership and snapshot metadata.
6. Purchase-line updates must not use SQLite `REPLACE`, because its delete-and-insert semantics can orphan or lose related override data. The repository uses UPDATE-then-INSERT within a transaction.
7. The Desktop 2.0.8 schema remains unchanged. No migration is registered and `PRAGMA user_version` remains 0 until a separately reviewed schema migration is implemented.
8. No live customer database or production branch is used by CI; tests use synthetic Desktop-generated fixtures only.

## Implemented checkpoint

- `BranchDatabaseRepository` validates the source snapshot, hashes it, copies it into the app-private database directory through a temporary file, rechecks compatibility and hash, then atomically promotes the copy.
- Existing branch database files are not silently replaced.
- `BranchDatabaseSession` provides branch-filtered counts and a transactional purchase-line upsert.
- The upsert rejects cross-branch writes and preserves related override rows by avoiding `INSERT OR REPLACE`.
- Robolectric tests cover source immutability, local copy creation, idempotent upsert, cross-branch write rejection, wrong-branch snapshot rejection and no-overwrite behavior.

## Still required before Phase 3 closure

- Implement the Android import domain models and shared row-validation behavior.
- Implement Excel workbook parsing and preview/rejection reporting.
- Implement transactional import with Desktop parity: master/milk validation, milk omission, branch restriction, duplicate merge, older-upload rejection, invoice recalculation, due-date rules, automatic completion, and import history.
- Preserve `PurchaseLineOverrides`, FollowUp user fields, modified due dates and audit history during imports.
- Add synthetic Desktop fixture-based repository/import tests, including rollback and repeated import behavior.
- Run JVM/Robolectric tests and compile instrumentation tests in CI. Emulator execution remains intentionally disabled by user instruction; do not report instrumentation runtime tests as passed.

## Explicitly out of scope

- Google OAuth or Drive API calls.
- Any upload/download or cloud snapshot promotion.
- Branch locks, leases, heartbeats, fencing tokens or recovery.
- Medical-document file synchronization.
- Live customer data, production branches or destructive database operations.

## Validation policy

CI may run JVM/Robolectric unit tests, static checks, APK assembly, signature verification and instrumentation APK compilation. It must not boot an emulator or execute `connectedDebugAndroidTest` for this workstream. A CI build pass is not an emulator/device runtime pass.
