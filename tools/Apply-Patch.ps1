param([string]$PatchPath, [switch]$Elevated)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Windows.Forms

if ([string]::IsNullOrWhiteSpace($PatchPath)) {
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    $dialog.Title = "Select Insurance Refill Patch"
    $dialog.Filter = "Insurance Refill patch (*.zip)|*.zip"
    $dialog.Multiselect = $false
    if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { exit 0 }
    $PatchPath = $dialog.FileName
}
$PatchPath = (Resolve-Path -LiteralPath $PatchPath).Path
$updater = Join-Path $PSScriptRoot "InsuranceRefill.Updater.exe"
if (-not (Test-Path -LiteralPath $updater)) { throw "Patch updater executable is missing." }

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin -and -not $Elevated) {
    $args = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -PatchPath "{1}" -Elevated' -f $PSCommandPath, $PatchPath
    $elevatedProcess = Start-Process -FilePath "powershell.exe" -Verb RunAs -ArgumentList $args -Wait -PassThru
    exit $elevatedProcess.ExitCode
}
if (-not $isAdmin) { throw "Administrator permission is required to update the Program Files installation." }

& $updater apply $PatchPath $PSScriptRoot --restart
if ($LASTEXITCODE -ne 0) { throw "Patch update failed. Review the updater error above." }
