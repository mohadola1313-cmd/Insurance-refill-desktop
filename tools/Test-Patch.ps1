param([Parameter(Mandatory=$true)][string]$UpdaterPath)
$ErrorActionPreference = "Stop"
$versionOutput = & $UpdaterPath --version
$versionExitCode = $LASTEXITCODE
$updaterVersion = (($versionOutput | Select-Object -First 1) -as [string]).Trim()
if ($versionExitCode -ne 0 -or $updaterVersion -ne "2.0.0") {
    throw "Expected updater 2.0.0, got '$updaterVersion' (exit $versionExitCode)."
}
Write-Host "Updater version check passed: $updaterVersion"
$root = Join-Path ([IO.Path]::GetTempPath()) ("InsuranceRefill-PatchTest-" + [guid]::NewGuid())
$install = Join-Path $root "install"
$payload = Join-Path $root "payload"
New-Item -ItemType Directory -Force -Path $install, $payload | Out-Null
try {
    Set-Content -LiteralPath (Join-Path $install "app-version.txt") -Value "1.0.0" -NoNewline
    Set-Content -LiteralPath (Join-Path $install "insurance-refill.db") -Value "DO-NOT-TOUCH" -NoNewline
    Set-Content -LiteralPath (Join-Path $install "Core.dll") -Value "old-core" -NoNewline
    $newFile = Join-Path $payload "Core.dll"
    [IO.File]::WriteAllText($newFile, "new-core", [Text.UTF8Encoding]::new($false))
    $versionedUpdater = Join-Path $payload "InsuranceRefill.Updater-1.0.1.exe"
    [IO.File]::WriteAllText($versionedUpdater, "versioned-updater", [Text.UTF8Encoding]::new($false))
    $hash = (Get-FileHash -LiteralPath $newFile -Algorithm SHA256).Hash
    $updaterHash = (Get-FileHash -LiteralPath $versionedUpdater -Algorithm SHA256).Hash
    $manifest = [ordered]@{
        fromVersion="1.0.0"; toVersion="1.0.1"
        files=@(
            [ordered]@{path="Core.dll";sha256=$hash},
            [ordered]@{path="InsuranceRefill.Updater-1.0.1.exe";sha256=$updaterHash}
        )
    }
    $manifestPath = Join-Path $root "patch.json"
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path ([IO.Path]::GetTempPath()) ("InsuranceRefill-valid-" + [guid]::NewGuid() + ".zip")
    [IO.Compression.ZipFile]::CreateFromDirectory($root, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    & $UpdaterPath apply $zip $install --no-dialog
    if ($LASTEXITCODE -ne 0) { throw "Valid patch was rejected." }
    if ((Get-Content (Join-Path $install "Core.dll") -Raw) -ne "new-core") { throw "Changed file was not updated." }
    if ((Get-Content (Join-Path $install "InsuranceRefill.Updater-1.0.1.exe") -Raw) -ne "versioned-updater") { throw "Versioned updater was not installed." }
    if ((Get-Content (Join-Path $install "insurance-refill.db") -Raw) -ne "DO-NOT-TOUCH") { throw "Database was modified." }
    if ((Get-Content (Join-Path $install "app-version.txt") -Raw) -ne "1.0.1") { throw "Version marker was not updated." }

    $badManifest = [ordered]@{ fromVersion="1.0.1"; toVersion="1.0.2"; files=@([ordered]@{path="Core.dll";sha256=("0" * 64)}) }
    [IO.File]::WriteAllText($manifestPath, ($badManifest | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    $badZip = Join-Path ([IO.Path]::GetTempPath()) ("InsuranceRefill-bad-hash-" + [guid]::NewGuid() + ".zip")
    [IO.Compression.ZipFile]::CreateFromDirectory($root, $badZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    & $UpdaterPath apply $badZip $install --no-dialog
    if ($LASTEXITCODE -eq 0) { throw "Invalid hash was accepted." }
    if ((Get-Content (Join-Path $install "Core.dll") -Raw) -ne "new-core") { throw "Failed patch changed the installed file." }
    if ((Get-Content (Join-Path $install "app-version.txt") -Raw) -ne "1.0.1") { throw "Failed patch changed installed version." }

    $wrongVersion = [ordered]@{ fromVersion="9.9.9"; toVersion="10.0.0"; files=@([ordered]@{path="Core.dll";sha256=$hash}) }
    [IO.File]::WriteAllText($manifestPath, ($wrongVersion | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    $versionZip = Join-Path ([IO.Path]::GetTempPath()) ("InsuranceRefill-wrong-version-" + [guid]::NewGuid() + ".zip")
    [IO.Compression.ZipFile]::CreateFromDirectory($root, $versionZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    & $UpdaterPath apply $versionZip $install --no-dialog
    if ($LASTEXITCODE -eq 0) { throw "Wrong source version was accepted." }
    Write-Host "Patch integration tests passed: apply, data protection, hash rejection, version rejection."
}
finally {
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
    @($zip, $badZip, $versionZip) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Remove-Item -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
