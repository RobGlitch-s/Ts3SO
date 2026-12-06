# SimsOnline tester kit: uninstall.
#
#   powershell -ExecutionPolicy Bypass -File uninstall.ps1 [-KeepInstall]
#
# Puts back every file install.ps1 replaced (from its "<file>.simsonline-backup" copies) and removes the files it
# added: SimLink.asi and wininet.dll in Game\Bin, Resource.cfg and the kit's packages in each profile, the desktop
# shortcut, and (unless -KeepInstall) the install folder with the controller and logs. Saves are left alone.
param(
    [switch]$KeepInstall
)

$ErrorActionPreference = "Stop"
$Here = $PSScriptRoot
. (Join-Path $Here "install-record.ps1")
$BackupSuffix = ".simsonline-backup"
function Say([string]$Text) { Write-Host "[uninstall] $Text" }

if (Get-Process -Name TS3W -ErrorAction SilentlyContinue) { Write-Host "[uninstall] STOPPED: close The Sims 3 first." -ForegroundColor Red; exit 1 }
# No @(...) around ConvertFrom-Json: Windows PowerShell emits a JSON array as one object, so @() would make it one row.
$RecordPath = Join-Path $Here "installed.json"
$rows = Get-Content $RecordPath -Raw | ConvertFrom-Json
$Record = @{}
$bad = @()
foreach ($row in $rows) {
    $Record[$row.target] = $row.how
    if ($row.how -notin @("added", "replaced", "kept")) { $bad += "unknown recovery state for $($row.target)" }
    elseif ($row.how -eq "replaced" -and -not (Test-Path -LiteralPath ($row.target + $BackupSuffix))) {
        $bad += "missing original backup $($row.target + $BackupSuffix)"
    }
}
if ($bad.Count -gt 0) {
    Write-Host ("[uninstall] STOPPED: " + ($bad -join "; ") + ". No files removed. Preserve installed.json and backups; restore the missing originals before retrying.") -ForegroundColor Red
    exit 1
}

# installed.json (install.ps1) says what the first install found at each target: put that back.
foreach ($row in $rows) {
    $target = $row.target
    $backup = $target + $BackupSuffix
    if ($row.how -eq "replaced" -and (Test-Path -LiteralPath $backup)) {
        Copy-Item -LiteralPath $backup -Destination $target -Force
        Say "$target restored"
    } elseif ($row.how -eq "added" -and (Test-Path -LiteralPath $target)) {
        Remove-Item -LiteralPath $target -Force
        Say "$target removed"
    } else {
        Say "$target left as it is ($($row.how))"
    }
    # Keep a restoration retryable if the copy or journal write fails.
    $Record.Remove($target)
    Save-InstallRecord $Record $RecordPath
    if ($row.how -eq "replaced") { Remove-Item -LiteralPath $backup -Force }
}

$link = Join-Path ([Environment]::GetFolderPath("Desktop")) "SimsOnline - join.lnk"
if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force; Say "desktop shortcut removed" }
Say "TS3 rebuilds scriptCache.package at its next start; the set-aside copies (scriptCache.simsonline-aside-*) can be deleted."

if (-not $KeepInstall) {
    Say "removing $Here (controller, logs, backups) ..."
    Set-Location $env:TEMP
    Remove-Item -LiteralPath $Here -Recurse -Force
}
Say "done."
