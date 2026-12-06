# Phase 4 and 5 — Android Google Drive and Branch Sessions

Status: implementation started on `feature/android-native-foundation`. No emulator or device runtime tests are permitted under the current user instruction.

## Phase 5 coordinator protocol

The Apps Script coordinator in `coordinator/Code.gs` is the atomic authority for branch leases and committed snapshot pointers. Drive is an object store, not the lock manager.

### Required Script Properties

- `BRANCH_ACCESS_JSON`: JSON object mapping branch IDs to approved Google account email arrays.
- `BRANCH_FOLDER_IDS_JSON`: JSON object mapping each branch ID to its Admin-owned Drive folder ID.
- `ADMIN_EMAILS_JSON`: JSON array of coordinator administrators.

Deploy as an Apps Script API Executable. The Android OAuth client and Apps Script project must share the same standard Google Cloud project, and the Google Apps Script API must be enabled. The active Google account email must be visible to Apps Script. If Apps Script returns no active email, the request is denied.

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

The source is not a deployed service. Before any branch session can be enabled, an administrator must create the Apps Script project, set the Script Properties, deploy the API Executable with the documented access policy, and configure the Android OAuth client. Until those external configuration steps and integration checks are complete, Android must remain in local-only mode.

## Validation

Run `node tools/test_branch_coordinator.mjs` for deterministic coordinator protocol tests. Android CI must continue to run JVM/Robolectric tests and APK compilation only. It must not boot an emulator or run `connectedDebugAndroidTest`.


## Implemented Android components

- `GoogleDriveRestClient`: Drive account identity check, immutable multipart snapshot upload, bounded download and SHA-256/size validation.
- `BranchSessionCoordinatorClient`: authenticated Apps Script requests, including ContentService response redirect handling.
- `BranchCloudSessionManager`: acquire, snapshot download/inspection, local/cloud conflict decisions, heartbeat, dirty marker, immutable upload/commit and release orchestration.
- `BranchSnapshotPackageBuilder`: checkpoint and close SQLite, validate the Desktop-compatible DB, create a bounded gzip package and hash it.
- `BranchDatabaseRepository`: local database hash comparison and safe cloud replacement with a verified retained recovery copy and rollback on promotion failure.
- Settings UI: Google Drive authorization, branch session acquisition, explicit recovery/conflict choices, upload and safe release.
- App supervisor: lease heartbeat every 25 seconds while active and safe idle close after 15 minutes. A heartbeat failure marks the session unhealthy and blocks writes.
- Import/reference UI: when a coordinator URL is configured, manual local-only branch opening is disabled; Master/Milk writes mark the cloud session dirty before the transaction.

## Safety and known activation limits

- Access tokens, session IDs and fencing tokens are process-memory only. Process death causes lease expiry; a later session must use the explicit recovery path.
- Drive snapshot files are immutable and retained. No automatic cleanup or deletion of historical snapshots is enabled.
- The Import screen now exposes sales workbook selection, preview and transactional confirmation; the confirmation marks the cloud lease dirty before the import transaction. Master and Milk confirmation paths do the same.
- The current native screens still do not implement the full Explore, Follow Up, medical-document or scanner workflows. Any future write path must call the session dirty marker before mutating SQLite.
- A live OAuth Android client, certificate SHA-1 registration, Drive API enablement, Admin-owned folder sharing, Apps Script deployment and per-branch Script Properties are external setup tasks. CI cannot create or verify those cloud resources.
- The coordinator's Script Properties and Apps Script ownership are security-critical. Only trusted administrators may edit the script or its properties.
- Android's coordinator API Executable deployment ID is injected at build time with `-PbranchCoordinatorDeploymentId=...`; the default CI build intentionally leaves it blank and therefore remains local-only.
- Until the external setup is complete and an authenticated two-device integration is verified, do not use real branch data or enable a production pilot.
