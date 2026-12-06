# Google Drive setup for Android

This guide is an administrator-only setup checklist. Do not use production branch data until the two-device integration gate is completed.

## 1. Google Cloud project

1. Create or select the organization-owned Google Cloud project.
2. Enable **Google Drive API**.
3. Configure the OAuth consent screen. The Android app requests `https://www.googleapis.com/auth/drive` because it must read and upload immutable snapshots inside the Admin-owned shared branch folder.
4. Add approved test users while the consent screen is in Testing mode. Google may require OAuth verification before broad external distribution.
5. Create an **Android OAuth client** for package `com.insurancerefill.android`. Register the SHA-1 certificate fingerprint for the exact signing key used by the APK.
6. Keep debug and release signing fingerprints separate. Do not commit signing keys or OAuth secrets to this repository.

## 2. Admin-owned Drive folders

Create one dedicated folder per branch under an Admin-owned Drive root. Share only the matching branch folder with that branch's approved Google account. Do not grant branch users access to other branch folders.

Record the exact Drive folder ID for each branch. Configure the same mapping in the Apps Script `BRANCH_FOLDER_IDS_JSON` property. The Android upload transport creates immutable snapshot files in the returned branch folder; the coordinator independently verifies parent folder, size and SHA-256 before updating its pointer.

## 3. Deploy the coordinator

Follow [coordinator/README.md](../coordinator/README.md). Link the Apps Script project to the same standard Google Cloud project used by the Android OAuth client, enable the Google Apps Script API, and deploy the script as an **API Executable** with access set to **Anyone with a Google account**.
- Branch access restricted by `BRANCH_ACCESS_JSON`
- Admin accounts restricted by `ADMIN_EMAILS_JSON`

The script must be owned by the organization/Admin and only trusted administrators may edit it or its Script Properties.

## 4. Build with the deployed endpoint

Pass the Apps Script API Executable deployment ID to Gradle:

```bash
gradle -p android -PbranchCoordinatorDeploymentId=API_EXECUTABLE_DEPLOYMENT_ID assembleDebug
```

The default CI build intentionally omits the URL and remains local-only. Do not add the deployed URL to a public source file if the deployment URL is considered internal configuration.

## 5. Required integration acceptance

Before a pilot:
1. Authorize an allowlisted account and confirm the email returned by Drive matches the branch allowlist.
2. Confirm a non-allowlisted account is denied.
3. Acquire the same branch from two different devices simultaneously; exactly one must succeed.
4. Confirm a second branch can acquire independently.
5. Mark a local change dirty, upload an immutable snapshot, and verify the coordinator's read-back hash.
6. Confirm a stale fencing token cannot heartbeat, commit or release.
7. Kill a client after marking dirty; wait for lease expiry; confirm the next client receives recovery-required and must explicitly choose local or cloud recovery.
8. Confirm normal close and 15-minute idle close both commit before releasing the lease.
9. Confirm a failed upload leaves the last committed cloud pointer and local recovery copy intact.

No live Google account, Drive folder, Apps Script API Executable deployment or two-device test has been performed by CI. These are manual external acceptance gates, not emulator tests.
