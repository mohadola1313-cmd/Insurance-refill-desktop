# Branch Coordinator Deployment

1. Create a new standalone Google Apps Script project. Do not deploy from a personal production script that performs unrelated work.
2. Copy `Code.gs` and `appsscript.json` into the project.
3. In **Project Settings → Script Properties**, add:
   - `BRANCH_ACCESS_JSON`: `{"P0661":["approved.branch.user@example.com"]}`
   - `BRANCH_FOLDER_IDS_JSON`: `{"P0661":"ADMIN_OWNED_BRANCH_FOLDER_ID"}`
   - `ADMIN_EMAILS_JSON`: `["admin@example.com"]`
4. Use the Admin-owned Drive branch folder. Grant each approved branch account the minimum Drive role needed to upload its own immutable snapshots. Never reuse a folder ID across branches.
5. Deploy as an **API Executable**:
   - Select deployment type: **API Executable**
   - Access: **Anyone with a Google account** (the code still enforces the email allowlist)
6. Authorize the requested Drive read-only and user-email scopes. Verify that a request from an allowlisted user returns their branch folder ID and a request from a non-allowlisted user is denied.
7. Set the API Executable deployment ID as the Android Gradle property `branchCoordinatorDeploymentId`, for example:
   `gradle -p android -PbranchCoordinatorDeploymentId=API_EXECUTABLE_DEPLOYMENT_ID assembleDebug`.
8. Configure the Android OAuth application for package `com.insurancerefill.android` and the signing certificate SHA-1. The Android authorization flow requests the Google Drive and user-email scopes. The Apps Script project and Android OAuth client must use the same standard Google Cloud project, and the Google Apps Script API must be enabled. The Google account email returned by Drive must match the allowlisted identity.

## Operational requirements

- The Apps Script project must remain owned and administered by the organization/Admin, not by an individual branch user.
- Script Properties are the authoritative branch access map and committed snapshot pointer store. Restrict editor access to trusted administrators.
- The API Executable runs under the calling user's OAuth identity. The coordinator checks `Session.getActiveUser().getEmail()` and applies its own branch allowlist.
- A branch snapshot file is immutable after upload. The coordinator reads the file back from Drive and verifies branch-folder membership, size and SHA-256 before changing its committed pointer.
- Keep the previous committed snapshot file until a separate retention/cleanup job is implemented and audited. The current coordinator intentionally does not delete historical snapshots.
- The coordinator is not deployed by CI. A green CI run validates source logic only, not the live Google account, OAuth consent, Drive sharing, common Cloud project or API Executable deployment.
