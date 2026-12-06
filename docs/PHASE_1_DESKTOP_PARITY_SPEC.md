# Phase 1 — Desktop 2.0.7 Functional Specification for Android Parity

Status: **Phase 1 audit and documentation complete; implementation blockers are carried into Phase 2 with explicit gates**  
Reference product: Windows Desktop **2.0.7**  
Reference commit: `e101bd65b0faaa746142cb020b55427fecb2ac1f`  
Android branch: `feature/android-native-foundation`  
Scope: document the Desktop contract and define Android parity tests. This document does not authorize changes to Desktop.

## 1. Evidence and version authority

The Desktop project file declares `AssemblyVersion=2.0.7.0`, `FileVersion=2.0.7.0`, and `InformationalVersion=2.0.7-google-drive`. The selected Git commit is the exact baseline used for this audit.

There are stale version labels in the baseline repository (for example, the README says 2.0.4 and the main XAML displays 1.0.7). For parity work, the project metadata and the agreed baseline commit are authoritative; the stale labels are not the application version.

Audited source areas include Core database/auth/import/refill/workspace/reference/migration/snapshot/medical-document services; WPF MainWindow and its event handlers; login, registration, user administration, central branch registry and Drive setup windows; Drive backup, branch snapshot, central reference and medical-document transport; existing automated tests and the Android scaffold.

## 2. Desktop feature inventory and Android parity map

| Desktop capability | Desktop behavior / source area | Android baseline |
|---|---|---|
| First-run Admin setup | Creates the first local Admin account | Not implemented |
| Sign in / sign out | Local PBKDF2 password verification; branch accounts additionally validate registered Google identity and central Drive approval | Not implemented |
| Branch registration | Branch ID, password, contact and Google email; first backup; central approval remains required | Not implemented |
| User administration | List users, approve/reject branch accounts, reset password, create approved branch user, delete branch locally | Not implemented |
| Central Branch Registry | Admin-owned Drive registry; Pending/Approved/Rejected; grants/revokes Drive permissions | Not implemented |
| Branch scope | Admin can select all branches or a branch; branch user is scoped to own branch | Not implemented |
| Master manager | Read column A, normalize/deduplicate codes, compare additions/removals, confirm replacement; historical sales remain | Not implemented |
| Milk classification | Independent code list; can merge with saved list or replace it; milk codes are valid independently of Master | Not implemented |
| Sales import | Multi-select Excel files; preview/validate; optionally omit Milk; transactional upsert and import history | Not implemented |
| Legacy Follow Up migration | Import old workbook, map old Status to Modified Status, archive unmatched rows, reconcile later | Not implemented |
| Explore calendar | Month calendar; counts invoices/lines/customers and incomplete customers; branch filter | Not implemented |
| Explore Conclusion | Customer/invoice summary for selected due-date period | Not implemented |
| Explore Details | All purchase lines for invoices with at least one line due in the selected period; includes completed lines; invoice-net filters | Not implemented |
| Explore Cards | Three invoice/customer cards per page; action, notes, status, due-date tools, WhatsApp and history | Not implemented |
| Snapshot behavior | One in-memory Explore snapshot shared across Conclusion, Details and Cards; rows keyed by PurchaseLineKey | Not implemented |
| Follow Up | Five predefined actions, notes up to 1,000 characters, updated timestamp/user | Not implemented |
| Completion status | Automatic status plus line/invoice manual overrides and reset | Not implemented |
| Due-date modification | Line-level or invoice-level modified due date and reset | Not implemented |
| Dashboard | Monthly total/complete/incomplete/approved counts, values, rates, five action categories and previous-month comparison | Not implemented |
| History | Search Membership ID, phone or item code; open invoice card; view medical documents | Not implemented |
| Saved prescriptions | Immutable local snapshot of invoice header and item lines; search and reopen | Not implemented |
| Medical documents | JPG/JPEG/PNG/PDF, max 25 MB, local-first, Drive sync queue/retry, preview/open, deletion checks | Not implemented |
| Excel/PDF exports | Conclusion, Details and Cards exports | Not implemented |
| WhatsApp | Open customer WhatsApp contact using the stored phone number | Not implemented |
| Local DB backup/restore | SQLite backup and restore; initialization preserves existing records | Not implemented |
| Branch daily backup | Own branch Drive account; verified rolling 24-hour backup | Not implemented |
| Central branch snapshots | Branch-isolated compressed SQLite snapshot; upload/read-back SHA-256; conflict choice; restore with safety backup | Not implemented |
| Central Master/Milk sync | Admin publishes versioned immutable JSON; branch verifies SHA-256/counts before transactional apply | Not implemented |
| Application updater | Channel-aware GitHub release check, patch download/hash verification, external updater handoff | Not in Android scope for Beta 1 unless separately approved |
| Performance diagnostics | Synthetic 5,000-line SQLite workspace baseline and query-plan reporting | Not implemented |

The current Android implementation contains only a native Compose shell, Arabic-first RTL layout, Dashboard placeholder, and bottom navigation. Explore, Follow-up and Settings are placeholders. No authentication, database persistence, Drive sync, branch lock, import, scanner or real business workflow is connected.

## 3. Desktop data contract

### 3.1 SQLite entities

The baseline database initializes these core tables:

- `Users`: local user ID, password hash/salt, role, approval, branch and contact.
- `MasterCodes`, `MilkCodes`: normalized reference code lists.
- `PurchaseLines`: canonical imported transaction line and calculated fields.
- `PurchaseLineOverrides`: line-level Modified Status / Modified Due Date and audit fields.
- `FollowUp`: invoice-level action, notes, Auto Status, Modified Status, Modified Due Date and audit fields.
- `ImportRuns`, `MasterRefreshRuns`, `MilkRefreshRuns`: operational history.
- `LegacyFollowUpRows`, `LegacyMigrationRuns`: legacy import archive and migration history.
- `SavedPrescriptions`, `SavedPrescriptionLines`: immutable prescription snapshots.
- `CentralReferenceState`: locally applied central reference version.
- `BranchDriveBackupState`: registered Drive account and last verified daily backup.
- `BranchCloudSnapshotState`: last base cloud version and local snapshot hash.
- `BranchSnapshotMetadata`: branch identity and snapshot format version.

The medical-document service creates two additional tables on demand: `MedicalDocuments` and `MedicalDocumentSyncQueue`. They are not part of the initial `Database.InitializeAsync` schema declaration, so snapshot compatibility must account for their optional presence.

### 3.2 Relationships and identities

- Purchase line primary identity: `MembershipId + FullTrxTime + Branch + ItemCode`.
- Invoice identity: `MembershipId + FullTrxTime + Branch`.
- Branch and item code are normalized to uppercase in the generated keys; Membership ID is trimmed but case-preserving.
- `FollowUp` uses one invoice-level record with `FollowUpKey = InvoiceKey`.
- `PurchaseLineOverrides` is keyed by `PurchaseLineKey`.
- Saved prescription lines reference their prescription header and cascade-delete with that header.
- Medical sync queue rows reference their medical document.

The generated keys are currently delimiter-joined strings. A portable implementation must preserve exact existing values for compatibility or introduce a formally versioned, collision-safe encoding with an explicit migration. Do not silently change key casing, date/time formatting, or delimiter semantics.

### 3.3 Import contract

1. Read the first worksheet of each selected workbook.
2. Required headers: Location, Receipt Number, Trx Month, Trx Date, Trx Time, Membership ID, Loyalty Name, Loyalty Phone, Code, Description, Quantity, Pre-Net Value. Nphies Payer Code is optional.
3. Normalize item codes and parse Excel date/time cells into `yyyy-MM-dd` and `HH:mm:ss`.
4. Validate branch, identity, date/time and code against Master or Milk.
5. Milk is independently valid even if absent from Master. If Include Milk is off, all Milk-coded rows are omitted, including codes also present in Master.
6. The import refuses an upload for a branch when its newest incoming date is not newer than that branch's latest stored date. When the batch contains a newer date, older matching identities in the same batch can still be upserted.
7. Rows with identical PurchaseLineKey values in the same import are merged by summing Quantity and Pre-Net Value.
8. Each affected invoice is recalculated inside the import transaction. Import history records accepted, rejected, inserted, updated, duplicate-merged and omitted-Milk counts.
9. A failed import must roll back without partial transaction data.

### 3.4 Invoice calculations

For each affected invoice:

- `TotalQuantity = sum(Quantity)` across the invoice lines.
- `AverageQuantity = TotalQuantity / number of stored lines`.
- `NetValueSum = sum(PreNetValue)` across the invoice lines.
- If any line is classified as Milk, the Milk due-date rule is used with total Milk quantity for that invoice.
- Otherwise the non-Milk rule uses AverageQuantity.
- If every line has an empty Loyalty Phone, CalculatedDueDate is stored as empty.
- The calculated due date is applied to all lines in the invoice.

Due-date rules:

| Condition | Interval |
|---|---:|
| Milk total quantity >= 10 | 28 days |
| Milk total quantity < 10 | quantity × 2.8, rounded away from zero |
| Non-Milk average <= 1.5 | 28 days |
| Non-Milk average > 1.5 and <= 2.5 | 56 days |
| Non-Milk average > 2.5 | 84 days |

### 3.5 Automatic completion and effective values

- On sales import, an older line becomes Auto Complete when a newer line exists with the same Membership ID, Branch and Item Code and a greater FullTrxTime. Quantity is not part of this comparison.
- Otherwise the automatic baseline remains Incomplete.
- Effective Status precedence in the current read path: line ModifiedStatus, then invoice FollowUp.ModifiedStatus, then PurchaseLines.AutoStatus.
- Effective Due Date precedence: line ModifiedDueDate, then invoice FollowUp.ModifiedDueDate, then CalculatedDueDate.
- Reset removes manual overrides and returns to the automatic/calculated value.
- Auto Status is generated by import logic; Explore reads it and does not independently recalculate it.

## 4. Follow Up and legacy migration contract

- The five actions are exactly: Customer ineligible for refill; Not contacted; Contacted with no answer; Contacted – customer approved refill; Contacted – customer rejected refill.
- Notes are trimmed, carriage returns removed, and capped at 1,000 characters.
- A Follow Up save requires a non-empty action or note.
- Invoice status changes affect current line overrides and persist an invoice-level ModifiedStatus so later-added lines inherit it.
- Invoice due-date changes are stored at FollowUp level; line due-date changes are stored in PurchaseLineOverrides.
- Legacy Status is normalized to Complete/Incomplete and imported as Modified Status, not Auto Status. Unmatched source rows are archived for reconciliation.

## 5. Explore snapshot contract

- The selected period is inclusive from FromDate through ToDate.
- The server snapshot loads all lines belonging to invoices with at least one effective due date inside the selected period; this is why a card/details view can show all lines for a qualifying invoice.
- Conclusion, Details and Cards use the same in-memory ExploreSnapshot.
- Snapshot rows are keyed by PurchaseLineKey; merging an existing key replaces the row instead of duplicating it.
- Save/status/due-date responses update the snapshot so the user can move between the three views without a full reload.
- Cards are invoice-oriented and paginated three per page.
- A member search is a separate view; query length is at least four characters, phone matching uses normalized digits suffix, and more than 50 matching customers is rejected.

## 6. Branch backup, snapshots and synchronization

### 6.1 Daily branch backup

- Branch uses its registered Google account; authenticated email must match the locally registered email.
- A compressed branch-only SQLite package is created and validated.
- Upload is read back and SHA-256 compared before the new backup is promoted.
- The successful-backup timestamp changes only after verification/promotion.
- The previous cloud backup is cleaned up only after the new one is committed.
- The app checks backup due state at startup and every ten minutes while open; the target interval is 24 hours.

### 6.2 Central branch snapshots

- Admin-owned Drive root contains a per-branch folder; approved branch receives root Viewer and own folder Writer.
- Snapshot is compressed SQLite, currently limited to 10 MB; local daily backup has a separate 250 MB limit.
- Snapshot metadata includes branch, version, size, SHA-256, timestamp and actor.
- Download validates Drive parent/folder, branch metadata, size and hash; it creates a safety backup before applying branch data transactionally.
- Snapshot sanitization removes other branches' sales/follow-up/prescriptions and all local Users, and clears selected local history/state tables.
- Current client synchronization uses a base-version/local-hash comparison and a conflict dialog (replace cloud, download cloud, or cancel).

### 6.3 Critical architectural limitation

The Desktop baseline has **no atomic branch-session lock or server-enforced single-writer lease**. Its optimistic version/hash comparison and conflict dialog do not prevent two devices from reading the same base version and racing to upload. Google Drive is not a transactional lock manager. Android must not claim one active session per branch until an atomic coordinator and fencing protocol are implemented and concurrency-tested. The agreed no-paid-backend direction should evaluate Google Apps Script LockService as the atomic coordinator, with Drive retaining snapshot files.

### 6.4 Snapshot isolation blocker

The snapshot sanitizer and validator explicitly handle PurchaseLines, FollowUp, LegacyFollowUpRows, SavedPrescriptions, Users and selected state/history tables. The optional MedicalDocuments and MedicalDocumentSyncQueue tables are not included in the branch sanitizer/validator/apply list. Since a full SQLite backup can contain these tables after the medical-document feature has initialized them, cross-branch medical-document metadata may be included in a branch snapshot unless separately sanitized. This is a **privacy/security blocker**: add tests with two branches' medical documents and prove that a branch package contains only its own documents and queue rows before enabling Android cloud snapshot sync.

## 7. Destructive and data-preservation behaviors requiring explicit treatment

| Operation | Current Desktop behavior | Android acceptance rule |
|---|---|---|
| Delete sales period | Deletes PurchaseLines in the date range; keeps FollowUp and line overrides so exact-key reimport can restore manual values; saved prescriptions remain | Preserve FollowUp, overrides and saved prescription snapshots |
| Delete whole branch | UI creates a full DB backup, then deletes PurchaseLines, line overrides, FollowUp, legacy rows, saved prescriptions and branch user | Treat as destructive. Require explicit confirmation and verified pre-delete backup. Do not reinterpret as ordinary sales deletion |
| Download cloud snapshot | Creates safety backup then replaces that branch's sales, overrides, FollowUp, legacy rows and saved prescriptions | Require explicit branch and version confirmation; preserve other branches and shared references |
| Master refresh | Replaces Master codes transactionally; historical sales and FollowUp remain | Preserve all operational history |
| Milk refresh | Merge or replace based on explicit user selection | Preserve selected merge/replace semantics |
| Reset manual status/due date | Clears only corresponding manual override(s); leaves Action and Notes | Do not clear unrelated Follow Up data |

A business-owner decision is still required on whether the whole-branch deletion behavior should remain destructive or be changed to retain Follow Up/prescriptions in a future Desktop release. Android must mirror the approved rule, not guess.

## 8. Authentication and security boundaries

- Local passwords are PBKDF2-HMAC-SHA256 with 210,000 iterations, 16-byte random salt and 32-byte derived hash.
- Five failed attempts trigger a 15-minute in-process lockout; this is not a distributed/server-side rate limiter.
- Local roles and approval fields are stored in SQLite and are not a trusted remote authorization authority.
- Branch sign-in checks the Google account against the Admin-owned central registry and Drive permissions.
- Admin-only shared Drive operations verify the central Admin Google identity and rely on Drive ACLs.
- Desktop SQLite is not encrypted by the application.
- Never put OAuth tokens, client secrets, passwords or private keys into the Android repository, logs, test vectors or snapshots.

Android must use secure Android credential/token storage, minimize retained secrets, validate branch identity and remote authorization, and clearly distinguish local convenience login from trusted central authorization.

## 9. Existing automated test baseline

At the reference commit, GitHub Actions run **47487128539** completed successfully. Its Windows job reports **31 tests passed, 0 failed**; restore, build, automated Core tests, Windows publish, isolated updater tests, patch creation, installer build and artifact uploads succeeded.

The test source contains 30 test methods (one theory contributes multiple test cases). Coverage includes:
- Excel optional Nphies header and formatting.
- PurchaseLineKey/InvoiceKey and due-date boundaries.
- Branch snapshot isolation and restore for the currently tested tables.
- Branch-case normalization and duplicate merge.
- Invoice calculation and manual override precedence/reset.
- Milk independence, omission and merge behavior.
- Upload date guard and mixed-date imports.
- Calendar customer counts and invoice completion.
- Legacy status migration.
- Delete-period preservation and exact-identity reimport.
- Authentication and local backup/restore.
- Integrated reference/customer-card workflow.
- Master refresh safety and normalization.
- Medical document deletion authorization and branch-limited pending uploads.
- Explore snapshot merge/update and due-period invoice-line loading.
- SQLite member-search behavior.

This CI result is a baseline for Desktop 2.0.7, not proof of live Google OAuth, Drive permissions, two-device conflict safety, Android compatibility or medical-document snapshot isolation.

## 10. Phase 1 acceptance checklist

Phase 1 closure is based on a complete, testable specification and explicit implementation gates. It does not mean the Phase 2 technical fixes have already been implemented.

1. [x] Reference commit and actual Desktop assembly version identified.
2. [x] Desktop screens and user-visible workflows inventoried.
3. [x] Core SQLite tables, identities and relationships documented.
4. [x] Import, validation, merge, calculation and status rules documented.
5. [x] Follow Up, legacy migration, Explore snapshot and history rules documented.
6. [x] Backup, Drive snapshot and central reference flows documented.
7. [x] Android scaffold compared against the Desktop inventory.
8. [x] Existing Desktop automated test baseline retrieved from CI (31 passed, 0 failed).
9. [x] Versioned JSON vectors (contract 1.0.0) and a Python validator are committed; the validator passed in Android CI run 47518599258.
10. [x] Medical-document isolation gap is documented as a hard blocker, with the required two-branch privacy test defined. Android Drive snapshot sync remains disabled until the sanitizer, validator and tests cover both medical-document tables.
11. [x] Android Beta 1 will not expose permanent whole-branch deletion. Any later deletion workflow requires a separate product decision, Admin-only authorization, verified pre-delete backup and explicit confirmation. This does not modify Desktop behavior.
12. [x] Portable compatibility baseline is defined: Desktop 2.0.7 snapshot format 1 and business-rule contract 1.0.0. Phase 2 must add explicit schema-version metadata/migrations and validate real Desktop-generated fixtures before live data access.
13. [x] Phase 1 report, feature map, risk gates, test vectors and CI evidence are published on the isolated Android branch.

**Phase 1 is closed.** The remaining items are implementation gates assigned to Phase 2; no Android Drive sync or live branch data access is allowed before they pass.

## 11. Phase 2 entry plan

Phase 2 is authorized after Phase 1 closure. Its first work package is the portable SQLite schema and compatibility foundation, in this order:

1. Define explicit schema-version metadata and migration registry without changing Desktop.
2. Generate sanitized, representative Desktop 2.0.7 snapshot fixtures (including optional medical-document tables).
3. Implement Android read-only inspection and integrity validation first; do not write live branch data yet.
4. Add two-branch snapshot isolation tests, including MedicalDocuments and MedicalDocumentSyncQueue.
5. Implement the portable repository and prove round-trip compatibility before enabling import or cloud synchronization.

UI feature implementation must not precede proof that Android can safely read/write the shared data model.
