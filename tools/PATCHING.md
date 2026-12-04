# Incremental patch updates

The application is installed once. Future application releases can be distributed as a ZIP containing only changed published files and patch.json.

## Build a patch
Keep an extracted published output from the previous release as the baseline. Publish the new application into another directory, then run:

    .\tools\New-Patch.ps1 -PreviousPublishDirectory .\baseline\win-x64 -CurrentPublishDirectory .\artifacts\win-x64 -FromVersion 1.0.0 -ToVersion 1.0.1 -OutputDirectory .\artifacts\patch

The script compares SHA-256 hashes and packages only added or changed files. It never deletes files that disappeared from a newer build. The updater executable is deliberately excluded from normal patches.

## Apply a patch
Close Insurance Refill, then double-click Apply-Patch.ps1 in the installation folder. It opens a file picker, requests administrator permission, applies the selected patch and restarts the application. Alternatively, run the updater directly from an elevated PowerShell session:

    .\InsuranceRefill.Updater.exe apply .\InsuranceRefill-Patch-1.0.0-to-1.0.1.zip "$env:ProgramFiles\Insurance Refill" --restart

The updater validates all relative paths and file hashes before changing any installed file. It stages every file first, backs up each affected existing file under %LOCALAPPDATA%\InsuranceRefill\Updates, then replaces only the listed files. If a replacement fails, it restores the files already changed. It does not modify SQLite databases, credentials, medical documents, sales imports, backups, or update staging.

## Release safeguards and limitations
- Preserve the previous published directory for every release; it is the baseline for the next incremental patch.
- SHA-256 detects corruption but does not authenticate the publisher. Production distribution must add Authenticode signing and verify a trusted signature before applying patches.
- File deletion and database schema migrations are intentionally unsupported in this first patch format; they require a separately reviewed explicit migration plan.
- The existing Setup installer remains for first installation and recovery. Normal updates should use incremental patch ZIPs.

## Repairing an existing updater installation

For machines still on the original 1.0.8 updater, install the separate
`InsuranceRefill-Updater-2.0.0-Setup-win-x64.exe` bootstrap package first.
It replaces only `InsuranceRefill.Updater.exe` in the existing default
`Program Files\Insurance Refill` folder and writes `updater-version.txt`.
It does not install or replace the desktop application, `app-version.txt`,
SQLite, credentials, backups, or user documents.

The bootstrap installer requires Windows administrator approval. Close
Insurance Refill before running it. After installation, the existing
`Apply-Patch.ps1` launcher can continue using the same updater filename,
but it now invokes engine 2.0.0. The updater also supports
`InsuranceRefill.Updater.exe --version` for a simple version check.
Running `InsuranceRefill.Updater.exe` directly now opens a patch file picker
and requests administrator permission automatically, so the old updater's
command-line usage error is no longer the only direct-launch behavior.

The 1.0.8-to-1.0.10 patch separately carries the versioned
`InsuranceRefill.Updater-1.0.10.exe` used by the updated desktop app for
future releases. The patch pipeline explicitly verifies that this file is
present in the generated archive.
