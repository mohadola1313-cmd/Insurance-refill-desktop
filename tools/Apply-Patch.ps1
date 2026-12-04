param(
 [string]$PatchPath,
 [string]$UpdaterPath,
 [string]$LogPath,
 [switch]$Elevated,
 [switch]$NoPause,
 [switch]$InteractiveSession
)
$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($LogPath)) {
 $LogPath = Join-Path $env:LOCALAPPDATA "InsuranceRefill-GoogleDrive\Updates\Update-Log.txt"
}
$exitCode = 0
function Write-UpdateLog {
 param([string]$Message)
 $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')] $Message"
 Write-Host $line
 try {
  $folder = Split-Path -Parent $LogPath
  if (-not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
  Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
 } catch { Write-Warning "Could not write update log: $($_.Exception.Message)" }
}
try {
 Add-Type -AssemblyName System.Windows.Forms
 if ([string]::IsNullOrWhiteSpace($PatchPath)) {
  $dialog = New-Object System.Windows.Forms.OpenFileDialog
  $dialog.Title = "Select Insurance Refill Patch"
  $dialog.Filter = "Insurance Refill patch (*.zip)|*.zip"
  $dialog.Multiselect = $false
  if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) {
   Write-UpdateLog "Update cancelled before files were changed."
   $exitCode = 0
  } else { $PatchPath = $dialog.FileName }
 }
 if (-not [string]::IsNullOrWhiteSpace($PatchPath)) {
  $PatchPath = (Resolve-Path -LiteralPath $PatchPath).Path
  if ([string]::IsNullOrWhiteSpace($UpdaterPath)) { $UpdaterPath = Join-Path $PSScriptRoot "InsuranceRefill.Updater.exe" }
  $UpdaterPath = (Resolve-Path -LiteralPath $UpdaterPath).Path
  Write-UpdateLog "Launcher started."
  Write-UpdateLog "Patch: $PatchPath"
  Write-UpdateLog "Updater: $UpdaterPath"
  Write-UpdateLog "Install directory: $PSScriptRoot"
  Write-UpdateLog "Identity: $([Security.Principal.WindowsIdentity]::GetCurrent().Name)"
  $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
  $principal = New-Object Security.Principal.WindowsPrincipal($identity)
  $isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
  if (-not $isAdmin -and -not $Elevated) {
   Write-UpdateLog "Administrator permission is required. Requesting elevation..."
   $childArgs = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $PSCommandPath + '" -PatchPath "' + $PatchPath + '" -UpdaterPath "' + $UpdaterPath + '" -LogPath "' + $LogPath + '" -Elevated -NoPause'
   $child = Start-Process -FilePath "powershell.exe" -Verb RunAs -ArgumentList $childArgs -Wait -PassThru -WindowStyle Hidden
   Write-UpdateLog "Elevated launcher exit code: $($child.ExitCode)"
   if ($child.ExitCode -ne 0) { throw "The elevated updater returned exit code $($child.ExitCode)." }
  } else {
   if (-not $isAdmin) { throw "Administrator permission is required to update the installation." }
   if (-not (Test-Path -LiteralPath $UpdaterPath -PathType Leaf)) { throw "Updater executable is missing: $UpdaterPath" }
   Write-UpdateLog "Running updater with administrator permissions..."
   & $UpdaterPath apply $PatchPath $PSScriptRoot --restart --log $LogPath 2>&1 |
    ForEach-Object { Write-UpdateLog ("Updater output: " + $_) }
   $updaterExitCode = $LASTEXITCODE
   Write-UpdateLog "Updater process exit code: $updaterExitCode"
   if ($updaterExitCode -ne 0) { throw "Patch update failed. Updater exit code: $updaterExitCode." }
  }
  Write-UpdateLog "UPDATE COMPLETED SUCCESSFULLY."
 }
} catch {
 $exitCode = 1
 Write-UpdateLog "ERROR: $($_.Exception.ToString())"
 try {
  $message = "The update could not be completed." + [Environment]::NewLine + [Environment]::NewLine +
   $_.Exception.Message + [Environment]::NewLine + [Environment]::NewLine + "Diagnostic log:" + [Environment]::NewLine + $LogPath
  [System.Windows.Forms.MessageBox]::Show(
   $message,
   "Insurance Refill update failed",
   [System.Windows.Forms.MessageBoxButtons]::OK,
   [System.Windows.Forms.MessageBoxIcon]::Error
  ) | Out-Null
 } catch { Write-Warning "Could not display update error dialog." }
} finally {
 if (-not $NoPause) {
  Write-Host ""
  Write-Host "Update log: $LogPath" -ForegroundColor Cyan
  [void](Read-Host "Press Enter to close this window")
 }
}
exit $exitCode
