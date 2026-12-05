# Phase 3 — Android Local SQLite Repository and Import Engine

Status: CLOSED — 2026-12-06. Final branch head `357d2e0bf84e424dad54fea9f29cb8f8a3e42de0`; final CI run #47573359016 completed successfully.
Branch: `feature/android-native-foundation`
Desktop compatibility baseline: 2.0.8 / snapshot format 1 / business-rule contract 1.0.0.

## Pinned Desktop 2.0.8 reference

The 2.0.8 reference is pinned to the reviewed fix branch `fix/cloud-restore-orphan-purchase-line-overrides`, PR #10 head commit `3f97220ce940808d8f4f33dd31481fef38655657`. PR #10 remains open/draft and the Desktop patch is not published or installed; this Android workstream consumes its source as a compatibility reference only.

Verified source parity between the 2.0.8 fix branch and the Desktop experimental branch:
- `Database.cs`: blob `65c0a22c768764a6ecc7439841817f7f91884e5f` — identical; no SQLite schema change.
- `RefillRules.cs`: blob `52bb0e5eaa9fd687f4ae3be68c9e101ed080f9c2` — identical.
- `ImportEngineService.cs`: blob `ba5d40110dbda6ffcbdefe7f13212948add853c0` — identical.
- `ExcelImportService.cs`: blob `7bff052de0eda4f5d454e73e9a933c8d58db1607` — identical.
- `BranchCloudSnapshotService.cs`: 2.0.8 blob `141321a0e7a88fcc6d97a6f0bbc318487497b44e` — copied into this Android branch for CI fixture generation, including the orphan PurchaseLineOverrides restore-collision fix.

Therefore the Android schema/key/import/due-date contract is grounded in the same Desktop source, while the 2.0.8 restore behavior is present in the fixture-generation baseline. No Desktop experimental or production branch was modified by this Android work.

## Scope

Phase 3 implements the native Android local-data layer and the sales import engine. It does not implement Google OAuth, Google Drive transport, branch-session coordination, cloud recovery, or production UI workflows; those remain later phases.

## Safety invariants

1. Only a snapshot accepted by `DesktopSnapshotInspector` for the requested branch may be used to bootstrap a local database.
2. The source snapshot is never opened writable and must remain byte-for-byte unchanged.
3. Bootstrap creates a separate app-private SQLite copy. It never overwrites an existing local branch database.
4. A local database session is permanently bound to one normalized branch ID.
5. Every write is transactional and checks branch ownership and snapshot metadata.
6. Purchase-line updates must not use SQLite `REPLACE`, because its delete-and-insert semantics can orphan or lose related override data. The repository uses UPDATE-then-INSERT within a transaction.
7. The Desktop 2.0.8 schema remains unchanged. No migration is registered and `PRAGMA user_version` remains 0 until a separately reviewed schema migration is implemented.
8. No live customer database or production branch is used by CI; tests use synthetic Desktop-generated fixtures only.

## Implemented checkpoint

- `BranchDatabaseRepository` validates the source snapshot, hashes it, copies it into the app-private database directory through a temporary file, rechecks compatibility and hash, then promotes the temporary copy with a same-directory move that refuses to replace an existing target.
- Existing branch database files are not silently replaced. Orphan `-wal`/`-shm` sidecars without a main database also block bootstrap so stale SQLite journal data cannot be attached to a new snapshot.
- `BranchDatabaseSession` provides branch-filtered counts and a transactional purchase-line upsert.
- The upsert rejects cross-branch writes and preserves related override rows by avoiding `INSERT OR REPLACE`.
- Robolectric tests cover source immutability, local copy creation, idempotent upsert, cross-branch write rejection, wrong-branch snapshot rejection and no-overwrite behavior.

## Implemented Phase 3 work

- Android import domain records and the shared key/due-date rule implementation.
- Desktop `.db.gz` package preparation with gzip CRC validation, compressed/expanded size limits, SHA-256 calculation, and raw SQLite signature checks. Raw source packages are never modified.
- Native Import screen wired into bottom navigation: branch snapshot bootstrap/reopen, Master compare-and-replace, Milk merge-or-replace, sales workbook preview and explicit import confirmation.
- Native XLSX reader for the first worksheet, shared strings, inline strings, formula cached values, Excel date/time serials, and numeric item-code zero masks. It reads sales columns by header and Master/Milk codes from column A.
- Desktop 2.0.8-compatible Master workflow: preview normalized incoming/current codes, show added/removed/unchanged counts, require explicit confirmation, then transactionally replace Master and record Added/Removed/Total. Historical purchase lines, Follow Up, PurchaseLineOverrides and saved prescriptions are untouched.
- Desktop 2.0.8-compatible Milk workflow: preview first, then either merge with the saved list (default) or replace it. Milk remains an independent classification list and does not require codes to exist in Master.
- Reference previews are bound to the exact incoming code set and current stored set. Commit rejects a changed workbook or a changed database reference list instead of applying a stale comparison.
- Import preview with accepted/rejected/milk-omitted counts and grouped rejection reasons.
- Native XLSX parsing streams worksheet rows and shared strings, handles nested OOXML shared/inline strings and custom numeric zero masks, and preserves leading-zero item codes (including numeric cells formatted as `00000`). ZIP entry count/expanded-size, row, column, cell, shared-string and XML metadata node/depth limits protect the parser from oversized or pathological workbooks.
- Reference comparisons normalize legacy whitespace/case variants. Master replacement rewrites the normalized incoming list as Desktop 2.0.8 does; Milk merge retains old codes by default and Milk replacement removes codes absent from the new file. Reference changes never delete sales, Follow Up or manual overrides.
- Transactional sales import with Desktop-compatible purchase-line and invoice keys, same-key duplicate quantity/value merge, branch restriction, newer-upload requirement, invoice-level recalculation, milk/non-milk due-date rules, upload-time automatic completion, and import history.
- Automatic completion is scoped to member/item identities touched by the upload; unrelated purchase lines and invoice statuses are not rewritten. Existing rows already marked Complete are not updated again.
- The local session exposes Effective Status and Effective Due Date resolution, with manual overrides taking precedence over automatic values.
- Existing FollowUp Action, Notes, ModifiedStatus, ModifiedDueDate, Updated and UpdatedBy are preserved. PurchaseLineOverrides, legacy follow-up rows and saved prescriptions are not replaced or deleted.
- Robolectric/JVM coverage for key and due-date parity, duplicate merge, invoice aggregation, manual FollowUp and PurchaseLineOverrides preservation, effective-value precedence, upload-time completion limited to affected identities, preserving completed status on historical reimport, older/equal upload rejection, stale-reference-preview rejection, milk omission, branch mismatch, atomic rollback, Master compare/replace with historical-data preservation, Milk merge/replace modes, XLSX parsing/leading-zero and localized-number preservation, ZIP/XML resource limits, and compressed snapshot preparation.
- CI no longer contains an emulator-runner step for Phase 3. Instrumentation tests are compile-only; no emulator boot or `connectedDebugAndroidTest` is permitted in this phase.

## Closure record — 2026-12-06

Final verification on branch head `357d2e0bf84e424dad54fea9f29cb8f8a3e42de0`:

- GitHub Actions run [#47573359016](https://github.com/mohadola1313-cmd/Insurance-refill-desktop/actions/runs/47573359016): **success**.
- Shared Desktop/Android business-rule vectors: **10/10 passed**.
- JVM/Robolectric suite: **39 tests passed, 0 failed, 0 ignored**.
- Desktop 2.0.8 synthetic snapshot generation and Android fixture validation: **passed**.
- Android SQLite instrumentation test APK: **compiled successfully**. It was not run on an emulator or physical device.
- Debug APK: assembled successfully; APK v2 signature verified; package metadata verified.
- Package: `com.insurancerefill.android`, versionName `0.1.0`, versionCode `1`.
- Debug APK SHA-256: `a5ac911937b8c943e85d40a3aca1be75305fb90a0385c78777d25f52f8b0e035`.
- Artifacts uploaded by the final run: debug APK, instrumentation test APK, JVM/Robolectric report and Desktop 2.0.8 sanitized snapshot fixture.
- Emulator workflow removed from the Android branch; no emulator boot or `connectedDebugAndroidTest` was executed. This is an intentional user-approved waiver, not a runtime test pass.
- The Android manifest has no INTERNET permission. No live customer data or production branch was opened or modified.
- No changes were merged into `main`, Windows Desktop production or the Desktop experimental branch.

Phase 3 is closed for the local-data/import scope defined above. Google Drive transport, cross-device branch locking/fencing, recovery and real-device release validation remain later phases and are not implied by this closure.

## Explicitly out of scope

- Google OAuth or Drive API calls.
- Any upload/download or cloud snapshot promotion.
- Branch locks, leases, heartbeats, fencing tokens or recovery.
- Medical-document file synchronization.
- Live customer data, production branches or destructive database operations.

## Validation policy

CI may run JVM/Robolectric unit tests, static checks, APK assembly, signature verification and instrumentation APK compilation. It must not boot an emulator or execute `connectedDebugAndroidTest` for this workstream. A CI build pass is not an emulator/device runtime pass.
