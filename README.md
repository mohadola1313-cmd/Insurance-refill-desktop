# Insurance Refill Desktop

Independent Windows desktop application built with C# WPF, .NET 8 and SQLite. This repository is separate from the legacy Google Apps Script portal.

## Current baseline

- Q1/Q2 Excel parser maps fields by header name.
- Item codes are normalized as text; leading zeroes are preserved.
- Excel date/time cells are parsed into date and time strings.
- Quantity and Pre-Net Value are parsed as decimals.
- The UI previews up to 100 parsed rows and reports parser warnings.
- SQLite schema and Master/Milk code repositories are included.
- Import validation enforces Master as the only authorization source. Milk is used only to classify milk products and apply the Keep Milk choice.

## Import authorization invariant

A product code is eligible only when present in Master. Being present in Milk alone never authorizes import. If a code is in Master and Milk, it is classified as milk; if Keep Milk is off, that otherwise-authorized row is omitted.

## Next milestone: Master Manager

Implement Master workbook upload, code extraction from column A, normalized Added/Removed/Unchanged comparison, preview, transactional snapshot replacement and refresh history. Removed Master codes must not silently delete historical sales.

## Build on Windows

Requires .NET 8 SDK.

```powershell
dotnet restore
dotnet build
dotnet run --project src/InsuranceRefill.Desktop
```

The checked-in baseline is source code; no EXE or installer is claimed at this stage.
