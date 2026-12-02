param(
    [string]$PatchPath,
    [switch]$Elevated,
    [switch]$NoPause,
    [switch]$InteractiveSession
)

# Explorer's "Run with PowerShell" closes its launcher after the script exits.
# Reopen this script in a dedicated interactive console so the final result stays visible.
if (-not $InteractiveSession -and -not $Elevated -and -not $NoPause) {
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -InteractiveSession"
    if (-not [string]::IsNullOrWhiteSpace($PatchPath)) {
        $escapedPatch = $PatchPath.Replace('"', '`"')
        $arguments += " -PatchPath `"$escapedPatch`""
    }
    Start-Process -FilePath "powershell.exe" -ArgumentList $arguments | Out-Null
    exit 0
}

$ErrorActionPreference = "Stop"
$exitCode = 0
$logPath = Join-Path $env:LOCALAPPDATA "InsuranceRefill\Updates\Update-Log.txt"

function Write-UpdateLog {
    param([string]$Message)
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $line = "[$timestamp] $Message"
    Write-Host $line
    try {
        $logDirectory = Split-Path -Parent $logPath
        if (-not (Test-Path -LiteralPath $logDirectory)) {
            New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
        }
        Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
    }
    catch {
        Write-Warning "Could not write update log: $($_.Exception.Message)"
    }
}

try {
    Add-Type -AssemblyName System.Windows.Forms

    if ([string]::IsNullOrWhiteSpace($PatchPath)) {
        $dialog = New-Object System.Windows.Forms.OpenFileDialog
        $dialog.Title = "Select Insurance Refill Patch"
        $dialog.Filter = "Insurance Refill patch (*.zip)|*.zip"
        $dialog.Multiselect = $false
        if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) {
            Write-Host "Update cancelled. No files were changed." -ForegroundColor Yellow
            $exitCode = 0
            return
        }
        $PatchPath = $dialog.FileName
    }

    $PatchPath = (Resolve-Path -LiteralPath $PatchPath).Path
    Write-UpdateLog "Starting patch: $PatchPath"

    $updater = Join-Path $PSScriptRoot "InsuranceRefill.Updater.exe"
    if (-not (Test-Path -LiteralPath $updater)) {
        throw "Patch updater executable is missing: $updater"
    }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    $isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

    if (-not $isAdmin -and -not $Elevated) {
        Write-UpdateLog "Administrator permission is required. Requesting elevation..."
        $escapedScript = $PSCommandPath.Replace('"', '`"')
        $escapedPatch = $PatchPath.Replace('"', '`"')
        $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$escapedScript`" -PatchPath `"$escapedPatch`" -Elevated -NoPause"
        $elevatedProcess = Start-Process -FilePath "powershell.exe" -Verb RunAs -ArgumentList $arguments -Wait -PassThru

        if ($elevatedProcess.ExitCode -ne 0) {
            throw "The elevated updater returned exit code $($elevatedProcess.ExitCode)."
        }

        Write-UpdateLog "Patch process completed successfully."
        Write-Host ""
        Write-Host "UPDATE COMPLETED SUCCESSFULLY." -ForegroundColor Green
        Write-Host "You can now open Insurance Refill."
        return
    }

    if (-not $isAdmin) {
        throw "Administrator permission is required to update the Program Files installation."
    }

    Write-UpdateLog "Running updater with administrator permissions..."
    & $updater apply $PatchPath $PSScriptRoot --restart
    $updaterExitCode = $LASTEXITCODE

    if ($updaterExitCode -ne 0) {
        throw "Patch update failed. Updater exit code: $updaterExitCode. Review the updater output."
    }

    Write-UpdateLog "Patch applied successfully."
    Write-Host ""
    Write-Host "UPDATE COMPLETED SUCCESSFULLY." -ForegroundColor Green
    Write-Host "The application can now be opened."
}
catch {
    $exitCode = 1
    Write-UpdateLog "ERROR: $($_.Exception.Message)"
    Write-Host ""
    Write-Host "UPDATE FAILED. No success is being reported." -ForegroundColor Red
    Write-Host "Please keep this message and the update log for troubleshooting."
}
finally {
    if (-not $NoPause) {
        Write-Host ""
        Write-Host "Update log: $logPath" -ForegroundColor Cyan
        [void](Read-Host "Press Enter to close this window")
    }
}

exit $exitCode
