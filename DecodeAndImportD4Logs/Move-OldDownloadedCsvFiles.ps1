<#
.SYNOPSIS
Moves all dated log file types older than seven days, using the filename timestamp.
.DESCRIPTION
Scans each signal folder beneath SourcePath, including nested folders. A filename
ending in _yyyyMMdd-HHmm with any extension(s), or no extension, supplies its date/time.
Files preserve their complete relative path, including signal and nested folders,
under DestinationPath. Includes CSV, gzip, .csv1, .datZ, and all other file types.
Files without a valid filename timestamp remain untouched. The script's historical
CsvFiles name is retained for compatibility; it no longer filters by extension.
Root-level files without a signal folder are ignored. Existing targets are never
overwritten. LastWriteTime and creation time are not used. Symbolic links and
junctions are skipped. Run with -WhatIf first; no folders are created in preview.
.EXAMPLE
.\Move-OldDownloadedCsvFiles.ps1 -WhatIf
.EXAMPLE
.\Move-OldDownloadedCsvFiles.ps1
.EXAMPLE
.\Move-OldDownloadedCsvFiles.ps1 -Cutoff '2026-11-25T00:00:00' -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [string]$SourcePath = 'C:\DownloadedLogs',
    [string]$DestinationPath = 'C:\DownloadedLogsOld',
    [datetime]$Cutoff = (Get-Date).AddDays(-7)
)

$ErrorActionPreference = 'Stop'
$source = Get-Item -LiteralPath $SourcePath -Force
if (-not $source.PSIsContainer) { throw "Not a directory: $SourcePath" }
if (($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'SourcePath must be a real directory, not a junction or symbolic link.'
}
$sourceFull = $source.FullName.TrimEnd('\')
$destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DestinationPath).TrimEnd('\')
if ($destinationFull.Equals($sourceFull, [StringComparison]::OrdinalIgnoreCase) -or
    $destinationFull.StartsWith($sourceFull + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $sourceFull.StartsWith($destinationFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Source and destination must be separate folders; neither may contain the other.'
}

# Reject links anywhere in an existing destination path before moving any files.
$ancestor = $destinationFull
while ($ancestor) {
    if (Test-Path -LiteralPath $ancestor) {
        $item = Get-Item -LiteralPath $ancestor -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Destination path contains a file or directory link: $ancestor"
        }
    }
    $ancestor = [IO.Path]::GetDirectoryName($ancestor)
}

function Get-SignalLogFiles {
    param([IO.DirectoryInfo]$SignalDirectory)
    $pending = New-Object 'System.Collections.Generic.Stack[System.IO.DirectoryInfo]'
    $pending.Push($SignalDirectory)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        if (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            Write-Warning "Skipping directory link: $($directory.FullName)"
            continue
        }
        foreach ($file in $directory.EnumerateFiles()) {
            if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) { $file }
        }
        foreach ($child in $directory.EnumerateDirectories()) { $pending.Push($child) }
    }
}

$namePattern = '_(?<Stamp>\d{8}-\d{4})(?:\..+)?$'
[long]$scanned = 0
[long]$eligible = 0
[long]$moved = 0
[long]$conflicts = 0
[long]$unrecognized = 0
[long]$failed = 0
$signalsWithMoves = New-Object 'System.Collections.Generic.HashSet[string]'
Write-Host ('Moving only filename timestamps strictly before {0:yyyy-MM-dd HH:mm:ss} (local time).' -f $Cutoff)
Write-Host "Source: $sourceFull"
Write-Host "Destination: $destinationFull"

Get-ChildItem -LiteralPath $sourceFull -Directory -Force | ForEach-Object {
    $signal = $_
    Get-SignalLogFiles -SignalDirectory $signal | ForEach-Object {
        $file = $_
        $scanned++
        $match = [regex]::Match($file.Name, $namePattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase)
        $timestamp = [datetime]::MinValue
        if (-not $match.Success -or -not [datetime]::TryParseExact(
            $match.Groups['Stamp'].Value, 'yyyyMMdd-HHmm', [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$timestamp)) {
            $unrecognized++
            return
        }
        if ($timestamp -ge $Cutoff) { return }
        $eligible++
        $relative = $file.FullName.Substring($sourceFull.Length).TrimStart('\')
        $target = [IO.Path]::GetFullPath((Join-Path $destinationFull $relative))
        if (-not $target.StartsWith($destinationFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Target escapes destination: $target"
        }
        $signalTarget = [IO.Path]::GetDirectoryName($target)
        # Inspect every existing ancestor to avoid following a junction or symlink.
        $ancestor = $signalTarget
        while ($ancestor) {
            if (Test-Path -LiteralPath $ancestor) {
                $entry = Get-Item -LiteralPath $ancestor -Force
                if (-not $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw "Unsafe destination directory: $ancestor"
                }
            }
            $ancestor = [IO.Path]::GetDirectoryName($ancestor)
        }
        if (Test-Path -LiteralPath $signalTarget) {
            $targetFolder = Get-Item -LiteralPath $signalTarget -Force
            if (-not $targetFolder.PSIsContainer -or
                ($targetFolder.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Signal destination is not a normal directory: $signalTarget"
            }
        }
        if (Test-Path -LiteralPath $target) {
            $conflicts++
            Write-Warning "Target already exists; source retained: $($file.FullName)"
            return
        }
        if ($PSCmdlet.ShouldProcess($file.FullName, "Move to $target")) {
            try {
                # CreateDirectory accepts literal paths and does nothing if already present.
                [void][IO.Directory]::CreateDirectory($signalTarget)
                # This overload never overwrites a target, even if another process creates it now.
                [IO.File]::Move($file.FullName, $target)
                $moved++
                [void]$signalsWithMoves.Add($signal.Name)
            }
            catch {
                $failed++
                Write-Warning "Move failed; check source and target: $($file.FullName): $($_.Exception.Message)"
            }
        }
    }
}

[pscustomobject]@{
    Cutoff = $Cutoff
    ScannedFiles = $scanned
    EligibleFiles = $eligible
    MovedFiles = $moved
    SignalFoldersWithMoves = $signalsWithMoves.Count
    ExistingTargetConflicts = $conflicts
    UnrecognizedNames = $unrecognized
    FailedMoves = $failed
    Preview = [bool]$WhatIfPreference
}
