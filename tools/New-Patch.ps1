param(
    [Parameter(Mandatory=$true)][string]$PreviousPublishDirectory,
    [Parameter(Mandatory=$true)][string]$CurrentPublishDirectory,
    [Parameter(Mandatory=$true)][string]$FromVersion,
    [Parameter(Mandatory=$true)][string]$ToVersion,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [ValidateSet("production","google-drive")][string]$Track = "production",
    [string]$ProductId = ""
)
$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($ProductId)) { $ProductId = if ($Track -eq "google-drive") { "InsuranceRefill.Desktop.GoogleDrive" } else { "InsuranceRefill.Desktop" } }
$previous = (Resolve-Path $PreviousPublishDirectory).Path
$current = (Resolve-Path $CurrentPublishDirectory).Path
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$work = Join-Path ([IO.Path]::GetTempPath()) ("InsuranceRefillPatch-" + [guid]::NewGuid())
$payload = Join-Path $work "payload"
New-Item -ItemType Directory -Force -Path $payload | Out-Null

$protected = @("insurance-refill.db", "app-version.txt", "firebase-desktop.json", "google-oauth-client.json")
$excludedDirectories = @("MedicalDocuments", "SalesImports", "Backups", "Updates")
$files = @()
Get-ChildItem -LiteralPath $current -File -Recurse | ForEach-Object {
    $relative = $_.FullName.Substring($current.TrimEnd('\').Length).TrimStart('\')
    $parts = $relative -split '[\\/]'
    if ($protected -contains $_.Name -or ($parts | Where-Object { $excludedDirectories -contains $_ })) { return }
    if ($relative -match 'InsuranceRefill(\.GoogleDrive)?\.Updater(\.exe|\.dll|\.deps\.json|\.runtimeconfig\.json)?

    $old = Join-Path $previous $relative
    $newHash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    $changed = -not (Test-Path -LiteralPath $old)
    if (-not $changed) {
        $oldHash = (Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash
        $changed = $oldHash -ne $newHash
    }
    if ($changed) {
        $destination = Join-Path $payload $relative
        New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $destination
        $files += [ordered]@{ path = $relative.Replace('\','/'); sha256 = $newHash }
    }
}
if ($files.Count -eq 0) { throw "No changed files found; refusing to create an empty patch." }
$manifest = [ordered]@{ track = $Track; productId = $ProductId; fromVersion = $FromVersion; toVersion = $ToVersion; files = $files }
$manifestPath = Join-Path $work "patch.json"
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
$trackPrefix = if ($Track -eq "google-drive") { "GoogleDrive-" } else { "" }
$zip = Join-Path $OutputDirectory ("InsuranceRefill-Patch-" + $trackPrefix + $FromVersion + "-to-" + $ToVersion + ".zip")
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($work, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Created incremental patch: $zip"
Write-Host "Changed files: $($files.Count)"
Remove-Item $work -Recurse -Force
) { return }

    $old = Join-Path $previous $relative
    $newHash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    $changed = -not (Test-Path -LiteralPath $old)
    if (-not $changed) {
        $oldHash = (Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash
        $changed = $oldHash -ne $newHash
    }
    if ($changed) {
        $destination = Join-Path $payload $relative
        New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $destination
        $files += [ordered]@{ path = $relative.Replace('\','/'); sha256 = $newHash }
    }
}
if ($files.Count -eq 0) { throw "No changed files found; refusing to create an empty patch." }
$manifest = [ordered]@{ fromVersion = $FromVersion; toVersion = $ToVersion; files = $files }
$manifestPath = Join-Path $work "patch.json"
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
$zip = Join-Path $OutputDirectory ("InsuranceRefill-Patch-" + $FromVersion + "-to-" + $ToVersion + ".zip")
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($work, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Created incremental patch: $zip"
Write-Host "Changed files: $($files.Count)"
Remove-Item $work -Recurse -Force
