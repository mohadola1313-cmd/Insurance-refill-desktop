# Insurance Refill Desktop — Firebase setup

This project uses the dedicated Firebase project insurance-refill-desktop-a6c63. Do not reuse the legacy Apps Script project's Firebase configuration.

## 1. Required Firebase services and billing

Enable Firebase Authentication, the default Firestore database, and Firebase Storage in this project.

The new central local-account authentication endpoint is deployed as a Firebase Cloud Function. Firebase Cloud Functions deployment and Firebase Storage require the Blaze pay-as-you-go plan. Do not deploy or upgrade billing without the project owner's approval. The desktop app remains usable locally if cloud services are not yet deployed, but cloud login and snapshots will not work.

## 2. Deploy the trusted authentication backend and rules

Install Node.js 20+ and Firebase CLI, then sign in with an account that has Firebase project deployment permissions.

From the repository root:

\`\`\`powershell
npm install --prefix functions
npm test --prefix functions
firebase use insurance-refill-desktop-a6c63
firebase functions:secrets:set DESKTOP_AUTH_BOOTSTRAP_SECRET
firebase deploy --only functions
\`\`\`

When prompted for DESKTOP_AUTH_BOOTSTRAP_SECRET, provide a randomly generated one-time secret. Keep it private. The same value is entered in the Admin device's firebase-desktop.json as bootstrapKey for the first Admin enrollment only. The application removes bootstrapKey from that file automatically after successful enrollment.

The Cloud Function is deployed as desktopAuth in us-central1, with these routes:
- POST /login: verifies the existing local username/password against the centrally synchronized PBKDF2 verifier and returns a Firebase custom token.
- POST /bootstrap-admin: enrolls the first local Admin exactly once, protected by the one-time bootstrap secret.
- POST /sync-users: accepts the Admin's local account directory after verifying the Admin custom-auth token.

Important rollout order:
1. Deploy the Cloud Function first with the command above. Keep the current Firestore and Storage rules unchanged during the desktop rollout.
2. Configure the first Admin device and install patch 1.0.5 on it. Then install 1.0.5 on every branch device.
3. Only after all active devices have moved to 1.0.5, deploy the stricter custom-auth rules:
   ```powershell
   firebase deploy --only firestore:rules,storage
   ```

Do not deploy the stricter rules while any device still runs 1.0.4. Version 1.0.4 uses Firebase Email/Password authentication; the new rules intentionally block that legacy sign-in method.

The backend never stores plaintext passwords. It stores the existing PBKDF2 hash and salt in desktopPortalLocalUsers, a collection that client security rules deny access to. Password verification and custom-token creation happen only in the trusted Cloud Function. Failed sign-ins are rate-limited.

## 3. Configure the first Admin device

Create or update:

%LOCALAPPDATA%\InsuranceRefill\firebase-desktop.json

Example:

\`\`\`json
{
  "projectId": "insurance-refill-desktop-a6c63",
  "apiKey": "YOUR_FIREBASE_WEB_API_KEY",
  "storageBucket": "insurance-refill-desktop-a6c63.firebasestorage.app",
  "bootstrapKey": "THE_ONE_TIME_SECRET_FROM_STEP_2"
}
\`\`\`

The authFunctionUrl property is optional. If omitted, the app uses:

https://us-central1-insurance-refill-desktop-a6c63.cloudfunctions.net/desktopAuth

Keep bootstrapKey only on the first Admin device. It is automatically removed after the first successful central Admin enrollment.

## 4. First Admin enrollment and branch-account synchronization

1. Open the desktop app on the Admin device and sign in with the existing local Admin username and password.
2. If no central Admin exists yet, the app uses the one-time bootstrap secret to enroll this same Admin account. No Firebase email/password is requested.
3. The app synchronizes the Admin's local account directory to the trusted backend. Only PBKDF2 hashes and salts are synchronized; plaintext passwords are not uploaded.
4. Whenever the Admin opens the app or closes User Management after creating, approving, rejecting, resetting, or deleting branch accounts, the local account directory is synchronized again.
5. Branch devices sign in with the same local username and password. The cloud session is obtained automatically after local sign-in; there is no separate Firebase sign-in dialog when searching, uploading, or downloading snapshots.

Use one canonical Admin device as the source of truth for the account directory. Full directory synchronization disables central accounts that are absent from that device's local Users table. Do not run Admin directory synchronization from a second Admin device whose local Users table is incomplete or different.

A branch account must exist and be approved in the Admin device's local Users table before it can authenticate centrally. Branch credentials must match the centrally synchronized account. If an Admin resets a branch password, the branch's next sign-in can verify against the central account and update that branch device's local password verifier automatically.

The backend issues a short-lived Firebase custom-auth token scoped to the local account's role and branch. Firebase Firestore and Storage rules accept only custom-auth sessions and enforce the branch profile. Legacy Firebase Email/Password identities cannot access the desktop collections or snapshot objects through the updated rules.

## 5. Central account data layout

- desktopPortalLocalUsers/{uid}: PBKDF2 password verifier, salt, local user ID, role, approval and branch. Client read/write is denied.
- desktopPortalUsers/{uid}: role, branch and enabled profile used by Firestore/Storage rules.
- desktopPortalSystem/authBootstrap: one-time Admin enrollment marker.
- desktopPortalAuthRateLimits/{key}: hashed rate-limit key for failed sign-in attempts.
- desktopPortalBranchSnapshots/{branch}: branch snapshot metadata.
- branchSnapshots/{branch}/snapshot.db.gz: compressed operational SQLite snapshot.

The backend disables central accounts that are removed from the synchronized Admin directory. The Admin account currently authenticated to the backend cannot be removed or replaced by a branch account.

## 6. Central Master and Milk references

The central reference publishing layout remains:
- desktopPortalReference/current: pointer to the last complete published release.
- desktopPortalReleases/{version}: immutable release metadata.
- desktopPortalReleases/{version}/masterChunks/{chunkId}: Master chunks.
- desktopPortalReleases/{version}/milkChunks/{chunkId}: Milk chunks.

Due Date rules remain compiled into the desktop application and are deliberately excluded from Firebase reference releases. Reference uploads are published as complete versions; branch downloads validate both datasets before replacing local Master and Milk atomically.

## 7. Branch cloud snapshots

Each branch operational snapshot is compressed and uploaded to Firebase Storage at branchSnapshots/{branch}/snapshot.db.gz. Firestore stores only metadata: version, SHA-256, size, object path, timestamp and updater. Snapshot packages are branch-isolated and exclude local Users/passwords and import/audit run tables. Master/Milk remain managed by the central reference release flow.

On a new branch device, sign in with the existing branch username/password, then use Data Panel → Branch Cloud Snapshot → Search cloud snapshot. If a snapshot exists, download it. If no snapshot exists, load local sales files and choose Sync local database to cloud.

If the cloud version changed while the device was offline and the local database also changed, the app presents the existing three-way conflict choices. A safety database backup is created before a cloud download is applied.
