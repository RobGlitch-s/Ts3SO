# Shared by the installer, local fork builder and uninstaller.
function Save-InstallRecord($Record, [string]$Path) {
    $dir = Split-Path -Parent $Path
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $rows = @($Record.Keys | Sort-Object | ForEach-Object {
        New-Object PSObject -Property ([ordered]@{ target = $_; how = $Record[$_] })
    })
    $temp = Join-Path $dir ("installed-" + [guid]::NewGuid().ToString("N") + ".tmp")
    try {
        ConvertTo-Json -InputObject $rows | Set-Content -LiteralPath $temp -Encoding UTF8
        if (Test-Path -LiteralPath $Path) { [IO.File]::Replace($temp, $Path, [NullString]::Value) }
        else { [IO.File]::Move($temp, $Path) }
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}

function Install-RecoverableFile([string]$Source, [string]$Target, $Record, [string]$RecordPath, [string]$BackupDir = "") {
    $backup = $Target + ".simsonline-backup"
    $known = $Record.Contains($Target)
    if ($known -and $Record[$Target] -notin @("added", "replaced", "kept")) {
        throw "unknown recovery state for ${Target}: $($Record[$Target]); preserve installed.json and backups."
    }
    if ($known -and $Record[$Target] -eq "replaced" -and -not (Test-Path -LiteralPath $backup)) {
        throw "missing original backup ${backup}; restore it before reinstalling."
    }
    if ((Test-Path -LiteralPath $Target) -and (Sha256 $Target) -eq (Sha256 $Source)) {
        if (-not $known) {
            $Record[$Target] = "kept"
            Save-InstallRecord $Record $RecordPath
        }
        return "already in place"
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Target) | Out-Null
    if ($BackupDir -and (Test-Path -LiteralPath $Target)) {
        $keep = Join-Path $BackupDir ($Target -replace '[:\\]+', '_')
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $keep) | Out-Null
        Copy-Item -LiteralPath $Target -Destination $keep -Force
    }
    if (-not $known -or $Record[$Target] -eq "kept") {
        if (Test-Path -LiteralPath $backup) {
            throw "unrecorded backup ${backup}; preserve it and resolve the earlier install before continuing."
        }
        if (Test-Path -LiteralPath $Target) {
            Copy-Item -LiteralPath $Target -Destination $backup
            $Record[$Target] = "replaced"
        } else {
            $Record[$Target] = "added"
        }
    }
    # Journal before the live write: even a failed copy or a later install step must be reversible.
    Save-InstallRecord $Record $RecordPath
    Copy-Item -LiteralPath $Source -Destination $Target -Force
    if ($Record[$Target] -eq "replaced") { return "replaced (backup kept)" }
    return "added"
}
