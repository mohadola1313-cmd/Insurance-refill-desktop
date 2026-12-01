# Insurance Refill Desktop

A Windows desktop migration of the Insurance Refill Portal using C# WPF, .NET 8 and SQLite. This repository is isolated from the legacy Apps Script project.

## Implemented

- Header-mapped Q1/Q2 Excel parser.
- Master workbook comparison and transactional replacement.
- Milk workbook refresh and classification.
- Master-only import authorization: Milk never authorizes a code absent from Master.
- Optional Keep Milk behavior after Master authorization.
- Transactional SQLite import with audit counts for inserted, updated, rejected, duplicate-merged and omitted-milk rows.
- Stable purchase-line key: Membership ID + full transaction timestamp + Branch + Item Code.
- Invoice key: Membership ID + full transaction timestamp + Branch.
- Duplicate item rows within one invoice are merged before invoice calculations.
- Older-only uploads are refused; overlapping rows can be upserted when the upload also contains a newer transaction date.
- Invoice average quantity, net-value sum, milk quantity and calculated Due Date are calculated and persisted at import time.
- Milk due rule: if an invoice contains any milk item, total milk quantity >= 10 gives 28 days; otherwise quantity × 2.8 rounded to the nearest day. All lines in that invoice receive the same calculated due date.
- Non-milk due rule: average quantity <= 1.5 gives 28 days; <= 2.5 gives 56 days; above 2.5 gives 84 days.
- A newer transaction for the same Membership ID + Branch + Item Code automatically completes the older purchase line, regardless of quantity.
- Manual Modified Status takes precedence over Auto Status. Invoice-level overrides are stored in FollowUp; line-level overrides are stored separately. Reset removes overrides and returns to calculated values.
- Conclusion calendar shows incomplete customer counts only. Details returns all due transactions for the selected date, including completed rows. Card supports invoice/line status, due-date overrides, original follow-up actions and notes, member search, and WhatsApp handoff.
- Legacy Follow Up Excel migration imports Action, Notes, old Status as Modified Status, Modified Due Date and audit fields. Unmatched rows are archived and can be reconciled after sales history is imported.
- Master/Milk refreshes do not delete historical sales or follow-up data.
- SQLite uses WAL and additive schema migrations to preserve existing local databases.

## Run and publish

```powershell
dotnet restore InsuranceRefill.Desktop.sln
dotnet build InsuranceRefill.Desktop.sln --configuration Release
dotnet run --project src/InsuranceRefill.Desktop
dotnet publish src/InsuranceRefill.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

GitHub Actions builds the Windows solution and publishes a self-contained Windows x64 artifact. Artifacts are temporary CI downloads, not a signed installer.

## Still required before production

- Port and test original login, registration approval, admin/branch roles and branch-level data isolation.
- Migrate historical sales data from the original branch sheets or re-import the authoritative raw Q1/Q2 workbooks. The legacy Follow Up migration is separate.
- Test with real Master, Milk, Q1, Q2 and customer Follow Up exports, including leading-zero item codes and mixed milk/non-milk invoices.
- Add database backup/restore, safe upgrade handling and a signed installer.
- Complete end-to-end regression tests for all original business rules and edge cases.

Do not use this build with production data until the remaining security, migration, backup and real-workbook tests are complete. The Apps Script production/legacy portal has not been modified.
