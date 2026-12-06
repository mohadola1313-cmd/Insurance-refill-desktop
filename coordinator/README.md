# Branch Coordinator Deployment

1. Create a new standalone Google Apps Script project. Do not deploy from a personal production script that performs unrelated work.
2. Copy `Code.gs` and `appsscript.json` into the project.
3. In **Project Settings → Script Properties**, add:
   - `BRANCH_ACCESS_JSON`: `{"P0661":["approved.branch.user@example.com"]}`
   - `BRANCH_FOLDER_IDS_JSON`: `{"P0661":"ADMIN_OWNED_BRANCH_FOLDER_ID"}`
   - `ADMIN_EMAILS_JSON`: `["admin@example.com"]`
   - `BRANCH_USERS_JSON`: `{}` (populated by approved access requests)
   - `ACCESS_REQUESTS_JSON`: `[]` (created automatically)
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


## Android account access

- Android authenticates the person with Google OAuth and sends the Google account email to this coordinator. The app's User ID is a branch-scoped identifier; passwords are not copied into branch snapshots or stored in Android.
- A new account calls `requestAccess`. This action is intentionally available to a Google-authenticated account that is not yet on the branch allowlist.
- An administrator reviews pending requests with `adminListAccessRequests`, then calls `adminApproveAccessRequest` or `adminRejectAccessRequest`. These actions require an email in `ADMIN_EMAILS_JSON`. Approval is refused until the branch's Admin-owned Drive folder exists in `BRANCH_FOLDER_IDS_JSON`.
- Approval writes both `BRANCH_USERS_JSON` (branch + User ID → Google email) and `BRANCH_ACCESS_JSON` (branch → approved Google emails). Sign-in checks both the branch allowlist and the exact User ID/email mapping. Admins may sign in without a branch User ID mapping.
- Keep `ADMIN_EMAILS_JSON`, `BRANCH_USERS_JSON`, `BRANCH_ACCESS_JSON`, and `ACCESS_REQUESTS_JSON` restricted to trusted script editors.
- Google identity is the authentication factor. This Android flow deliberately does not ask for or transmit the Desktop password; adding password parity would require a separately reviewed password-authentication protocol and migration of credentials, not reuse of the Desktop local Users table.
- These source changes do not deploy the coordinator. Deploy the updated script version and verify it with separate Admin and non-Admin Google accounts before enabling production access.


### Existing-account migration

Before enabling the new Android login screen, seed `BRANCH_USERS_JSON` for already-approved accounts. Example:

```json
{"P0661":{"existing-user-id":"approved.branch.user@example.com"}}
```

The email must also exist in `BRANCH_ACCESS_JSON`. Existing allowlist entries without a User ID mapping remain blocked at the Android sign-in screen until an Admin maps them. To review requests in the Apps Script editor, run `adminPendingAccessRequests()`; to approve or reject, invoke `adminApproveAccessRequest(requestId)` or `adminRejectAccessRequest(requestId)` from a temporary helper function using the returned request ID. Remove the temporary helper after review.
