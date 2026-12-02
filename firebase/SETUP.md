# Central Firebase project for Insurance Refill Desktop

This Firebase project is intentionally separate from the legacy Apps Script portal. Do not reuse the legacy project's project ID, API key, service account, Firestore database, or security rules.

## 1. Create the new project

1. Open https://console.firebase.google.com/ and create a new project, for example `insurance-refill-desktop-central`.
2. Add a Web app to the project. The Web app registration is used only to obtain the Firebase project's public Web API key; it does not create a website.
3. In **Authentication → Sign-in method**, enable **Email/Password**.
4. In **Firestore Database**, create the default database in a region appropriate for the organization. The desktop client uses the default database.
5. In **Firestore → Rules**, deploy the contents of `firestore.rules` from this folder. Do not leave test mode enabled.

## 2. Provision the first Admin safely

1. In **Authentication → Users**, create the Admin's email/password account.
2. Copy the Admin user's Firebase UID.
3. In **Firestore → Data**, create collection `desktopPortalUsers`, document ID equal to that UID, with fields:
   - `role` (string): `admin`
   - `enabled` (boolean): `true`
   - `branch` (string): `ALL`
4. Create each branch user's Email/Password account in Authentication and a matching `desktopPortalUsers/{uid}` document:
   - `role` (string): `branch`
   - `enabled` (boolean): `true`
   - `branch` (string): exact branch code/name used by the desktop application.
5. Never allow branch users to create or edit their own profile. The rules deliberately deny this.

The first Admin profile is provisioned in the Firebase Console because no client can safely grant itself Admin rights. Additional account administration can later be moved to a trusted server/Cloud Function.

On each Windows installation, complete the app's existing first-run local Admin setup using credentials controlled by the central Admin. The local Admin must also pass Firebase Admin sign-in before the Master and Milk reference-management panels unlock. Branch staff should use their local branch account and their matching Firebase branch account. The Firebase profile is the authority for central reference permissions.

## 3. Configure each Windows device

Create this file on each device:

`%LOCALAPPDATA%\InsuranceRefill\firebase-desktop.json`

with this shape (replace the placeholders with values from **Project settings → General → Your apps**):

```json
{
  "projectId": "YOUR_NEW_PROJECT_ID",
  "apiKey": "YOUR_FIREBASE_WEB_API_KEY"
}
```

The API key is a project identifier, not an admin credential. Never put a service-account private key in the desktop app.

## 4. Data layout and publishing behavior

- `desktopPortalUsers/{uid}`: centrally provisioned user role, enabled flag and branch.
- `desktopPortalReference/current`: pointer to the last complete published release.
- `desktopPortalReleases/{version}`: immutable release metadata.
- `desktopPortalReleases/{version}/masterChunks/{chunkId}`: Master chunks.
- `desktopPortalReleases/{version}/milkChunks/{chunkId}`: Milk chunks.

Due Date rules are compiled into the desktop application and are deliberately excluded from Firebase reference releases. To change them, issue a reviewed application update/patch; do not edit Firestore fields or local SQLite settings.
- `milkQuantityThreshold`, `milkThresholdDays`, `milkMultiplier`
- `nonMilkLowMaximum`, `nonMilkMidMaximum`
- `nonMilkLowDays`, `nonMilkMidDays`, `nonMilkHighDays`

The publishing service writes all chunks first, marks the release as `published`, then updates the current pointer last. Branch clients therefore cannot discover an incomplete upload. A download validates Master and Milk row counts and validates the rule ranges before any local replacement is attempted. The local SQLite update of Master, Milk and rules is one transaction. Rule changes apply to future sales imports; existing due dates are intentionally not recalculated automatically.

## 5. Legacy-system isolation

This project uses a different Firebase project and different collection names. Do not add these rules or documents to the legacy `insurance-refill-portal` project. No legacy Apps Script files or settings need to change.
