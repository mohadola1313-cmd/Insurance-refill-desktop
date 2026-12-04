# Insurance Refill Desktop – Google Drive Version

Windows desktop application built with C# WPF, .NET 8 and local SQLite. This experimental product track is isolated from production `main` and uses Google Drive instead of Firebase. Firebase Blaze is not required; no Firebase client, configuration or backend is included in this branch.

## Current architecture

- **Local database:** SQLite remains the operational database on each device.
- **Central Admin Drive:** owned by `mohadola131313@gmail.com`, with the root folder `Insurance Refill Portal Central`.
- **Central branch registry:** `branch-registry.json` stores branch ID, registered Google email, approval state and the Admin-owned branch snapshot folder ID.
- **Branch access:** approved branch accounts receive Viewer access to the central root and Writer access only to their own branch snapshot folder.
- **Master/Milk:** Admin publishes immutable versioned JSON releases. Uploads are read back and SHA-256 verified before the current-release pointer changes. Branch downloads verify hashes and counts before applying both reference tables in one SQLite transaction.
- **Branch snapshots:** compressed, branch-isolated SQLite snapshots are stored in each branch's dedicated Admin-owned Drive subfolder. The snapshot is read back and hash/size verified before promotion. Admin can inspect, upload or restore an individual branch snapshot.
- **Daily backup:** each branch keeps its own Google Drive account and the existing verified rolling 24-hour backup. A new backup is verified before the previous backup is removed.
- **Medical documents:** a separate Google Drive synchronization path remains in the application and has separate access/retention considerations.

## Branch onboarding

1. A branch creates its local branch account and verifies its own Google Drive backup account.
2. Admin opens **Central Branch Registry**, enters the branch ID and Google email, and saves the entry as Pending.
3. Admin approves the branch. The app shares the central root as Viewer and the branch-specific snapshot folder as Writer, then commits the approved registry entry.
4. The branch signs in with its local password and the same registered Google account. The app checks the central registry and Drive permissions on every branch sign-in.
5. If Admin rejects the branch or changes its registered email, old Drive access is revoked after the central registry update.

## Data and security boundaries

- Google OAuth verifies the Google account and Drive ACLs. The Admin-owned Drive folder and its permissions are the authority for central branch approval.
- Local passwords remain local conveniences; they are not a server-side identity provider. Branch approval is checked against the central Drive registry.
- A desktop client plus Drive files does not provide the same trusted server-side enforcement as Firebase Auth plus Cloud Functions. Do not treat locally editable SQLite role values as authoritative for Admin actions.
- No service-account private key, OAuth refresh token, API secret or signing secret is committed to source control.
- SQLite is not encrypted by this application. Protect the Windows account and local database file.
- CI builds do not prove live Drive sharing, OAuth consent or account recovery behavior. Validate with real Admin and branch Google accounts before operational rollout.

## Build, tests and Patch updates

The GitHub Actions workflow builds the Windows x64 app, runs automated core tests, creates a channel-specific incremental Patch, tests the isolated updater, produces SHA-256 files, and builds the Installer.

Patch updates are the default delivery format. Each update uses a new version, a known previous-version baseline, changed files only, a tested updater, and a rollback-safe application path. The current experimental version is **2.0.4**. The Patch is uploaded as a GitHub Actions Artifact; no public Release or production deployment is made automatically from this branch.

Useful project files:
- `tools/New-Patch.ps1` – creates incremental Patch packages.
- `tools/Test-Patch.ps1` – validates updater behavior and channel isolation.
- `tools/Apply-Patch.ps1` – local patch launcher.
- `docs/GOOGLE_DRIVE_ONLY_MIGRATION.md` – migration contract and implementation status.

## Local development

```powershell
dotnet restore InsuranceRefill.Desktop.sln
dotnet build InsuranceRefill.Desktop.sln --configuration Release
dotnet test InsuranceRefill.Desktop.sln --configuration Release --no-build
dotnet run --project src/InsuranceRefill.Desktop
```

The Installer is unsigned; Windows SmartScreen may show a warning. This branch is for controlled testing with copied data. Production `main` has not been modified.
