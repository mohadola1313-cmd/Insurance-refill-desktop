# Insurance Refill Desktop

A Windows desktop migration of the Insurance Refill Portal using C# WPF, .NET 8 and SQLite. This repository is separate from the legacy Apps Script project. The desktop build is intended for controlled testing with copied data before any production migration.

## Implemented

- First-run Admin setup, password-hashed local accounts, sign-in, branch self-registration, Admin approval/rejection, Admin-created branch accounts and password change.
- Branch-scoped data access: Branch users can only explore and import their assigned branch; Admin can select one branch or All Branches.
- Modern Home / welcome screen with **Developed by Mohamed Adel**, styled login, consistent WPF visual theme and status colors.
- Data Panel with Admin-only Master comparison/refresh and Milk classification, multi-file Sales upload, Keep Milk, stored sales date range, and scoped date-range deletion. Deleting sales lines preserves Follow Up and saved prescription snapshots.
- Sales Excel parser maps required columns by header names and accepts multiple workbooks in one selection. Imported source workbooks are archived locally under `%LOCALAPPDATA%\\InsuranceRefill\\SalesImports`; previous archived files are not removed by later imports.
- Master workbook comparison and transactional replacement.
- Milk workbook refresh and classification.
- Sales item-code matching uses the independent Master and Milk references: Master authorizes standard items, while a Milk code is recognized directly even when it is absent from Master. The Keep Milk choice controls whether matched Milk sales lines are retained in the import.
- Transactional SQLite import with audit counts for inserted, updated, rejected, duplicate-merged and omitted-milk rows.
- Stable purchase-line key: Membership ID + full transaction timestamp + Branch + Item Code.
- Invoice key: Membership ID + full transaction timestamp + Branch.
- Duplicate item rows within one invoice are merged before invoice calculations.
- Older-only uploads are refused; overlapping rows can be upserted when the upload also contains a newer transaction date.
- Invoice average quantity, net-value sum, milk quantity and calculated Due Date are calculated and persisted at import time.
- Due Date rules are fixed application business logic: Milk quantity >= 10 gives 28 days; below 10 gives quantity × 2.8 rounded away from zero. Non-milk average quantity <= 1.5 gives 28 days; <= 2.5 gives 56 days; above 2.5 gives 84 days. Rule changes are delivered only through a new application release/patch; central reference sync cannot change them.
- Default non-milk rule: average quantity <= 1.5 gives 28 days; <= 2.5 gives 56 days; above 2.5 gives 84 days.
- A newer transaction for the same Membership ID + Branch + Item Code automatically completes the older purchase line, regardless of quantity.
- Line-level Modified Status takes precedence over Auto Status. Invoice completion is derived from all purchase lines: every line must be Complete for the invoice to be Complete; any Incomplete line keeps the invoice Incomplete and its calendar badge visible. Legacy invoice-level Status is retained in Follow Up for history but does not override line-derived completion.
- Interactive monthly calendar with yellow incomplete days and green fully completed due days. Explore opens a customer Conclusion summary, detailed item rows and a 2-column customer card gallery.
- Conclusion displays Member ID, Loyalty Phone, Loyalty Name, Last Purchase Day, Due Date, Sum of Pre-Net Value, Status and Notes. Details adds Item Code and Quantity.
- Analysis Dashboard reuses the legacy portal's core monthly measures: total, complete, incomplete, completion rate, approved refills, total/approved Pre-Net Value and action distribution. Includes previous-month comparison.
- History searches Membership ID, Loyalty Phone or Item Code. Invoice-line snapshots remain available as legacy sales history only. Medical prescriptions and reports are handled by the separate Medical Documents module.
- Legacy Follow Up Excel migration imports Action, Notes, old Status as Modified Status, Modified Due Date and audit fields. Unmatched rows are archived and can be reconciled after sales history is imported. Re-import will not overwrite newer local follow-up edits with older timestamps.
- Master/Milk refreshes do not delete historical sales or follow-up data.
- Central reference synchronization (separate Firebase project): Admin publishes versioned Master and Milk references; branch devices authenticate against a centrally provisioned Firebase account and download read-only releases into local SQLite. Due Date business rules are not part of this sync; sales history and Follow Up are not included.
- Branch Cloud Snapshot synchronization: each branch can publish a compressed, branch-isolated SQLite operational snapshot to Firebase Storage. A new device can search for the latest snapshot before loading local sales files, download it with SHA-256 validation, or start locally and synchronize later. If the cloud version changed while the device was offline, the user can replace the cloud copy, download the cloud copy and cancel the local sync, or cancel without changing local data. Local users/passwords are never uploaded.
- SQLite uses WAL and additive schema migrations to preserve existing local databases.
- Local database initialization, password change, **Save Database Backup** and **Import Database Backup** controls for Admin. Restore automatically creates a safety backup of the current database before replacing it.
- Admin Branch Cloud Files panel: select a branch, search cloud snapshot metadata to verify existence, upload that branch's current local data, or download the cloud copy. Downloads validate SHA-256 and size, create a safety backup, and replace only the selected branch's operational data.
- Main workspace displays the installed application version.
- Windows x64 self-contained publish and Inno Setup installer. The installer creates a Start Menu shortcut and a Desktop shortcut.

## Download a test build

1. Open the [GitHub Actions runs](https://github.com/mohadola1313-cmd/Insurance-refill-desktop/actions).
2. Select the latest successful run for branch `feature/master-manager`.
3. Download `InsuranceRefill-Desktop-Installer-win-x64` and extract the artifact ZIP.
4. Run `InsuranceRefill-Setup-win-x64.exe`. The installer creates a Desktop shortcut. You can also download `InsuranceRefill-Desktop-win-x64` for the portable published files.
5. On first launch, create the local Admin account, sign in, then have the Admin load the shared local Master and Milk reference workbooks before branch users import Sales files.

The local database is stored at:

`%LOCALAPPDATA%\InsuranceRefill\insurance-refill.db`

## Version 1.0.13 updater reliability

- Fixes safe patch replacement when Windows temporarily locks an application file.
- Adds a locked-file retry integration test and verifies direct incremental patches from 1.0.8 through 1.0.12.
- Existing user data, SQLite databases and local files remain outside the patch payload.

## Version 1.0.7 test changes

- Update downloads use unique per-attempt temporary and final filenames to avoid collisions with a previously opened or locked patch file.
- Update failures identify the stage that failed (download, checksum retrieval, checksum verification, or finalization).
- The Admin cloud snapshot tools and local database backup/import controls are available from the Data Panel.

## Incremental application updates

The sign-in screen includes **Check for updates**. It checks the latest public GitHub release, downloads the patch matching the installed version, verifies the published SHA-256 checksum, then launches the standalone updater with Windows elevation and restarts the application. The updater validates each file in the patch, backs up affected application files, and never modifies SQLite databases, Firebase configuration, medical documents or local backup folders. The initial Setup installer still includes the updater and remains available for first installation and recovery. See [tools/PATCHING.md](tools/PATCHING.md) for the patch format and safeguards.

## Build and test locally

```powershell
dotnet restore InsuranceRefill.Desktop.sln
dotnet build InsuranceRefill.Desktop.sln --configuration Release
dotnet test InsuranceRefill.Desktop.sln --configuration Release --no-build
dotnet run --project src/InsuranceRefill.Desktop
dotnet publish src/InsuranceRefill.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

GitHub Actions restores and builds the Windows solution, runs automated core tests, publishes a self-contained Windows x64 build, creates the installer and uploads both artifacts. The installer is currently **unsigned**; Windows SmartScreen may display a warning.


- Master and Milk reference tables are global within one local SQLite database and are editable only by Admin. Cross-device distribution is implemented on the `feature/central-reference-sync` branch but requires a newly created Firebase project and per-device configuration before it can be used.

## Central reference distribution (separate Firebase project)

See [firebase/SETUP.md](firebase/SETUP.md) before enabling this feature. Create a brand-new Firebase project; never reuse the legacy `insurance-refill-portal` project. The Admin must first authenticate with the central Firebase Admin account to unlock Master and Milk reference management. The Admin publishes both references as immutable releases. Branch devices authenticate using their centrally provisioned Firebase accounts and apply a validated release to local SQLite atomically. Branches cannot write central references under the supplied Firestore security rules. Use the **Central Reference Sync** button on the Admin device to publish and on each branch device to download the latest release.

Each device needs `%LOCALAPPDATA%\\InsuranceRefill\\firebase-desktop.json` containing the new project's `projectId` and public Web API `apiKey`. A Firebase account must match the local app role and, for branch users, the assigned branch. The initial Admin and branch accounts/profiles are provisioned manually in Firebase Console. Rule changes affect future sales imports; existing due dates are not recalculated automatically.

## Medical Documents (new)

- Upload JPG, JPEG, PNG and PDF medical prescriptions/reports (maximum 25 MB) against a Membership ID.
- Files are copied to `%LOCALAPPDATA%\\InsuranceRefill\\MedicalDocuments\\<Branch>\\<MembershipID>` and indexed in SQLite; the sales period deletion workflow does not touch them.
- Duplicate uploads for the same Membership ID, branch and SHA-256 are detected.
- Google Drive synchronization uses the configured folder ID `1nQRyCCyC8IS7oUwiTv073dQFcIJZ4MhL`. To enable it, create a Google Cloud OAuth Client ID of type Desktop App, enable Google Drive API, download the OAuth client JSON and place it at `%LOCALAPPDATA%\\InsuranceRefill\\google-oauth-client.json`. On first sync, the app opens Google sign-in and stores the refresh token in the local app data token folder.
- The current cloud sync is user-authorized direct Drive access; it does not implement branch isolation, server-side access control, file encryption, remote delete propagation or conflict resolution. Do not use real sensitive medical documents until these controls and retention requirements have been reviewed. Use test documents only during initial testing.
- Each device keeps its own local cache. Use **Sync with Google Drive** to download remote files and upload pending local files.

## Not yet enabled / production cautions

- Central Master/Milk synchronization requires setup from `firebase/SETUP.md`; it is not connected to the legacy Firebase project. Due Date rule changes require a new application patch. Medical Documents has a separate Google Drive file-sync workflow.
- Cloud accounts are provisioned in Firebase Authentication and their role/branch profiles in `desktopPortalUsers`. The desktop client does not contain a service-account private key.
- Local SQLite is not encrypted. Protect the Windows account and database file.
- Verify authentication, branch isolation and user approval with multiple Windows accounts and real branch data.
- Import historical sales from original branch sheets or re-import authoritative raw Q1/Q2 workbooks, then import the original customer Follow Up export. Follow Up migration is separate from sales migration.
- Test with copied Master, Milk, Q1, Q2 and Follow Up exports, including leading-zero item codes, mixed milk/non-milk invoices, overlapping uploads, old-date rejection, saved prescription snapshots, period deletion and restore.
- The new installer and UI have passed the automated GitHub build/test pipeline, but still require hands-on Windows testing and business-rule verification before production use.

The legacy Apps Script production platform has not been modified.
