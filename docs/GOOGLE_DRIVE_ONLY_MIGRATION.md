# Google Drive-only migration

Target branch: `feature/google-drive-only-no-firebase`

Central administrator account (configuration value, not a credential):
- `mohadola131313@gmail.com`

## Non-negotiable constraints
- Firebase Blaze must not be enabled.
- Production `main` must not be changed by this migration.
- Branch databases remain local SQLite databases.
- Each branch keeps its own Drive backup account and verified 24-hour backup.
- The Admin Drive owns central branch registry and reference-data releases (Master/Milk).
- Branch accounts receive read-only access to published reference data.
- No Google password, OAuth refresh token, service-account private key, or signing secret is committed to source control.

## Existing implementation audit
The current Google Drive backup service already:
- authenticates the branch's Google account through OAuth;
- checks the authenticated email against the locally registered branch email;
- stages a compressed SQLite package;
- verifies the uploaded object by downloading it and comparing SHA-256;
- promotes the new backup only after verification and removes older backups afterwards;
- tracks the 24-hour backup timestamp locally.

This is only the branch backup path. It does not replace Firebase central services.

Firebase dependencies still present in the desktop application include:
- login fallback and cloud identity bootstrap in LoginWindow/MainWindow;
- central synchronization of local users/credentials;
- branch cloud snapshot search, download, and upload;
- Master/Milk central reference publishing and download;
- cloud identity refresh and authorization checks.

## Required replacement architecture
1. Admin Drive bootstrap: OAuth sign-in as the configured Admin email; create/find a dedicated root folder; verify ownership and persist folder IDs as non-secret configuration.
2. Branch registry: centrally maintained registry with branch ID, registered email, approval state, and folder references. Admin changes are made only by the Admin account. A local cached copy is not authoritative.
3. Branch onboarding: branch signs into Google; verify actual email; Admin approves the branch; only then permit branch access. Email changes require an Admin-controlled registry update.
4. Reference data: Admin publishes immutable versioned Master/Milk files plus metadata (version, timestamp, SHA-256). Branches have Viewer access and verify hash before applying to SQLite.
5. Branch backup: retain the existing verified 24-hour backup mechanism; enforce due status at startup and periodically while running.
6. Branch database transfer: replace Firebase branch snapshot endpoints with Drive files in Admin-controlled folders, with conflict/version checks and a validated local SQLite apply.
7. Authentication boundary: Drive OAuth proves the Google account identity and Drive permissions. It does not, by itself, provide a secure server-side password/role authority. Never treat a client-editable SQLite role as authoritative for privileged Admin operations. Admin-only mutations must be enforced by Drive ACLs and an Admin-only workflow.

## Migration sequence
- Phase A: introduce central Drive options, folder bootstrap, metadata models, and integrity tests.
- Phase B: implement Admin registry and branch approval workflow.
- Phase C: migrate Master/Milk publishing and branch read-only download.
- Phase D: migrate branch cloud snapshot operations and remove Firebase calls from MainWindow.
- Phase E: replace login fallback/user sync with an explicitly documented identity model; retain local password login only as a local convenience, not as proof of central authorization.
- Phase F: remove Firebase packages/configuration/functions only after repository-wide reference search and passing build/tests.

## Important limitation
A Drive-only desktop architecture can avoid Firebase/Blaze, but it cannot honestly reproduce Firebase Auth + trusted Cloud Functions using only a client application and shared Drive files. Any workflow requiring trusted approval, protected roles, or server-enforced policy must be enforced through Google account/Drive permissions and a controlled Admin process, or use a separate trusted backend. The app must not claim stronger protection than this model provides.

## Current status
This file records the migration contract and audit. It does not claim that Firebase has already been removed or that the application is ready to deploy.


## Implementation status (December 2026)

Implemented on `feature/google-drive-only-no-firebase`:
- Isolated Google Drive build and Patch pipeline.
- Versioned Master/Milk releases in the Admin-owned central Drive folder with SHA-256 read-back verification.
- Admin-controlled branch registry and Drive permission provisioning (root Viewer, branch snapshot subfolder Writer).
- Branch-isolated snapshot transport through Admin-owned branch folders; local snapshot packaging, validation and transactional apply remain in Core.
- MainWindow branch snapshot and central reference paths no longer call Firebase.
- Branch sign-in checks the central Drive registry and registered Google email.
- Daily verified branch backup continues to use the branch's own Drive account.

Still requiring live-account validation:
- First Admin OAuth consent and ownership of the central folder.
- Admin add/approve/reject flows and Drive permission propagation.
- Branch sign-in, email mismatch and revoked-access scenarios.
- Snapshot upload/download/conflict scenarios across two separate Windows devices.
- Email-change migration and recovery workflow.
- Final repository-wide Firebase removal and release validation.

CI success verifies compilation, automated Core tests, Patch creation/updater tests and Installer packaging only. It does not prove live Google Drive authorization or sharing behavior.
