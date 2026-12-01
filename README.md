# Insurance Refill Desktop

Independent Windows desktop application built with C# WPF, .NET 8 and SQLite. This repository is separate from the legacy Google Apps Script portal.

## Current capabilities

- Q1/Q2 Excel parser maps fields by header name.
- Item codes are normalized as text; leading zeroes are preserved where present in the workbook's displayed cell value.
- Excel date/time cells are parsed into date and time strings.
- Quantity and Pre-Net Value are parsed as decimals.
- Master Manager reads product codes from column A of an Excel workbook.
- Master Manager compares the incoming code list against the stored snapshot and previews Added, Removed and Unchanged counts.
- Master replacement is committed in a SQLite transaction only after explicit confirmation.
- Each successful Master refresh is recorded in `MasterRefreshRuns`.
- Historical `PurchaseLines` are not deleted when a Master code is removed.
- SQLite database is stored at `%LocalAppData%\\InsuranceRefill\\insurance-refill.db`.

## Import authorization invariant

A product code is eligible only when present in Master. Being present in Milk alone never authorizes import. If a code is in Master and Milk, it is classified as milk; if Keep Milk is off, that otherwise-authorized row is omitted.

## Master Manager workflow

1. Select the new Master workbook.
2. The app reads column A, trims whitespace, normalizes casing, preserves leading zeroes where represented by Excel, and de-duplicates codes.
3. The app compares the new set with the stored set.
4. The preview reports Added, Removed and Unchanged. There is no fabricated Updated count because the current Master source is code-only.
5. Confirm the update. SQLite replaces the Master snapshot and writes refresh history in one transaction.
6. If any write fails, the transaction is rolled back. Existing sales history is untouched.

## Build on Windows

Requires .NET 8 SDK.

```powershell
dotnet restore InsuranceRefill.Desktop.sln
dotnet build InsuranceRefill.Desktop.sln --configuration Release
dotnet run --project src/InsuranceRefill.Desktop
```

GitHub Actions runs a Windows build for pushes to `main` and `feature/master-manager`.

## Current limitation

The app currently supports Master upload/compare/commit and Q1/Q2 parsing preview. Full Q1/Q2 validation and import into PurchaseLines, Milk file management, business rules, and EXE/installer packaging are subsequent milestones.
