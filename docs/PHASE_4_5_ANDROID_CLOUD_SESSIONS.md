# Phase 4 and 5 — Android Google Drive and Branch Sessions

Status: implementation started on `feature/android-native-foundation`. No emulator or device runtime tests are permitted under the current user instruction.

## Phase 5 coordinator protocol

The Apps Script coordinator in `coordinator/Code.gs` is the atomic authority for branch leases and committed snapshot pointers. Drive is an object store, not the lock manager.

### Required Script Properties

- `BRANCH_ACCESS_JSON`: JSON object mapping branch IDs to approved Google account email arrays.
- `BRANCH_FOLDER_IDS_JSON`: JSON object mapping each branch ID to its Admin-owned Drive folder ID.
- `ADMIN_EMAILS_JSON`: JSON array of coordinator administrators.

Deploy the web app to execute as the accessing user. The active Google account email must be visible to Apps Script. If Apps Script returns no active email, the request is denied.

### Protocol

1. `acquire` obtains a branch lease and a monotonically increasing fencing token. A live lease cannot be stolen.
2. `heartbeat` extends the lease using coordinator time.
3. `markDirty` records local changes. A dirty lease cannot be released.
4. The client uploads an immutable snapshot object into the configured branch folder and reads it back.
5. `commitUpload` independently reads the Drive object, verifies folder, size and SHA-256, then atomically advances the committed snapshot pointer only if the supplied base version still matches.
6. `release` is accepted only after local changes have been committed and recovery has been resolved.

The coordinator never renames a shared `latest` object. It stores the committed Drive file ID as the authoritative pointer, so a stale client cannot promote an old file after its fencing token expires.

### Crash recovery

If a dirty lease expires, the next owner receives a recovery-required state. It must explicitly choose `keep-local` (the new session remains dirty and must upload) or `restore-cloud` (only after the client has restored the last committed snapshot). The old session's fencing token is rejected.

### Actions

- `state`
- `acquire`
- `heartbeat`
- `markDirty`
- `commitUpload`
- `resolveRecovery`
- `release`

### Deployment gate

The source is not a deployed service. Before any branch session can be enabled, an administrator must create the Apps Script project, set the Script Properties, deploy the web app with the documented identity mode, and configure the Android OAuth client. Until those external configuration steps and integration checks are complete, Android must remain in local-only mode.

## Validation

Run `node tools/test_branch_coordinator.mjs` for deterministic coordinator protocol tests. Android CI must continue to run JVM/Robolectric tests and APK compilation only. It must not boot an emulator or run `connectedDebugAndroidTest`.
