# Insurance Refill Desktop

Windows desktop migration of the Insurance Refill Portal, built with C# WPF, .NET 8 and SQLite. This repository is separate from the legacy Apps Script portal.

## Implemented foundation
- Q1/Q2 Excel parser maps required columns by header names and preserves displayed item-code text.
- Master workbook manager compares Added / Removed / Unchanged codes and replaces the Master snapshot transactionally.
- Milk workbook manager replaces the classification list transactionally and records refresh history.
- Sales import validates every row against Master. Milk membership never authorizes import.
- Keep Milk controls whether Master-authorized milk rows are included.
- Import batches use SQLite transactions and stable identity: Membership ID + full transaction timestamp + Branch + Item Code.
- Duplicate item-code rows with the same stable key are merged before persistence.
- Older uploads are refused against the latest stored transaction date.
- Automatic completion is persisted separately: a newer transaction for the same Membership ID + Branch + Item Code completes the older line.
- Master and Milk refreshes do not delete historical PurchaseLines or FollowUp records.
- FollowUp schema separates Auto Status and Modified Status and includes notes, action, modified due date and audit fields.

## Core original business rules
- Purchase line identity: Membership ID + Full Trx Time + Branch + Item Code.
- Invoice grouping identity: Membership ID + Trx Time + Branch.
- Milk due-date interval: total milk quantity >= 10 gives 28 days; otherwise quantity × 2.8 rounded away from zero.
- Non-milk due-date interval: average quantity <= 1.5 gives 28 days; <= 2.5 gives 56 days; above 2.5 gives 84 days.
- Auto completion: newer transaction for the same membership, branch and item code marks older lines Complete, regardless of quantity.
- Effective status must prefer non-empty Modified Status over Auto Status; reset clears only the override.

## Build and publish
Run dotnet restore InsuranceRefill.Desktop.sln, then dotnet build InsuranceRefill.Desktop.sln --configuration Release.
Run locally with dotnet run --project src/InsuranceRefill.Desktop.
Create a self-contained Windows x64 single-file publish with: dotnet publish src/InsuranceRefill.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true.
A signed installer and automatic upgrade mechanism are not yet included.

## Verification and remaining work
These changes require a successful Windows CI build and real workbook testing before use. Full original Conclusion / Details / Card experience, invoice-based due-date persistence and calculation integration, manual FollowUp editing/reset workflows, historical-data migration from Google Sheets, and final installer/release packaging remain outstanding. Do not use against production data until these pass.
