# Insurance Refill Desktop

A Windows desktop migration of the Insurance Refill Portal using C# WPF, .NET 8 and SQLite. This repository is separate from the legacy Apps Script project.

## Implemented

- First-run Admin setup, password-hashed local accounts, sign-in, branch self-registration, Admin approval/rejection, Admin-created branch accounts and Admin password reset.
- Branch-scoped data access: Branch users can only explore and import their assigned branch; Admin can select one branch or All Branches.
- Q1/Q2 Excel parser maps required columns by header names.
- Master workbook comparison and transactional replacement.
- Milk workbook refresh and classification.
- Master-only import authorization: Milk never authorizes a code absent from Master.
- Keep Milk controls whether Master-authorized milk rows are included.
- Transactional SQLite import with audit counts for inserted, updated, rejected, duplicate-merged and omitted-milk rows.
- Stable purchase-line key: Membership ID + full transaction timestamp + Branch + Item Code.
- Invoice key: Membership ID + full transaction timestamp + Branch.
- Duplicate item rows within one invoice are merged before invoice calculations.
- Older-only uploads are refused; overlapping rows can be upserted when the upload also contains a newer transaction date.
- Invoice average quantity, net-value sum, milk quantity and calculated Due Date are calculated and persisted at import time.
- Milk due rule: if an invoice contains any milk item, total milk quantity >= 10 gives 28 days; otherwise quantity × 2.8 rounded to the nearest day. All lines in that invoice receive the same calculated due date. Transactions without a customer phone do not enter the due calendar.
- Non-milk due rule: average quantity <= 1.5 gives 28 days; <= 2.5 gives 56 days; above 2.5 gives 84 days.
- A newer transaction for the same Membership ID + Branch + Item Code automatically completes the older purchase line, regardless of quantity.
- Manual Modified Status takes precedence over Auto Status. Invoice-level overrides are stored in FollowUp; line-level overrides are stored separately. Reset removes overrides and returns to calculated values.
- Conclusion calendar shows incomplete customer counts only. Details returns all due transactions for the selected date, including completed rows. Card supports invoice/line status, due-date overrides, original follow-up actions and notes, member search, and WhatsApp handoff.
- Legacy Follow Up Excel migration imports Action, Notes, old Status as Modified Status, Modified Due Date and audit fields. Unmatched rows are archived and can be reconciled after sales history is imported. Re-import will not overwrite newer local follow-up edits with older timestamps.
- Master/Milk refreshes do not delete historical sales or follow-up data.
- SQLite uses WAL and additive schema migrations to preserve existing local databases.
- Admin-only database backup and restore use SQLite's online backup API. Restore automatically creates a safety backup of the current database before replacing it.

## Run and publish

```powershell
dotnet restore InsuranceRefill.Desktop.sln
dotnet build InsuranceRefill.Desktop.sln --configuration Release
dotnet test InsuranceRefill.Desktop.sln --configuration Release --no-build
dotnet run --project src/InsuranceRefill.Desktop
dotnet publish src/InsuranceRefill.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

GitHub Actions restores and builds the Windows solution, runs automated core tests, and publishes a self-contained Windows x64 artifact. CI artifacts are temporary downloads, not a signed installer.

## Still required before production

- Verify authentication, branch isolation and user approval with multiple Windows accounts and real branch data. Local SQLite is not encrypted; protect the Windows account and database file.
- Import historical sales from original branch sheets or re-import the authoritative raw Q1/Q2 workbooks, then import the original customer Follow Up export. The Follow Up migration is separate from sales migration.
- Test with real Master, Milk, Q1, Q2 and customer Follow Up exports, including leading-zero item codes, mixed milk/non-milk invoices, overlapping uploads and old-date rejection.
- Add database encryption, safe upgrade handling, password recovery and a signed installer.
- Complete end-to-end regression tests for all original business rules and edge cases.

Do not use this build with production data until security, migration, backup and real-workbook tests pass. The legacy Apps Script production platform has not been modified.
