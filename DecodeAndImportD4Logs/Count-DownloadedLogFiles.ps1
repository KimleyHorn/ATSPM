<#
.SYNOPSIS
Counts files and their total size beneath each immediate downloaded-log folder,
sorted by file count descending, with a nonempty-folder rollup.
.EXAMPLE
.\Count-DownloadedLogFiles.ps1
.EXAMPLE
.\Count-DownloadedLogFiles.ps1 -Path 'D:\DownloadedLogs' -CsvPath 'D:\file-counts.csv'
.EXAMPLE
.\Count-DownloadedLogFiles.ps1 -DirectOnly
#>
[CmdletBinding()]
param(
    [string]$Path = 'C:\DownloadedLogs',
    [switch]$DirectOnly,
    [string]$CsvPath
)

$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $Path -Force
if (-not $root.PSIsContainer) { throw "Not a directory: $Path" }

function Get-LogFileCount {
    param([System.IO.DirectoryInfo]$Directory, [bool]$Recurse)

    [long]$csv = 0
    [long]$gzip = 0
    [long]$other = 0
    [long]$sizeBytes = 0
    $scanErrors = @()
    # Process one file at a time rather than retaining a large file list in RAM.
    Get-ChildItem -LiteralPath $Directory.FullName -File -Force -Recurse:$Recurse `
        -ErrorAction SilentlyContinue -ErrorVariable scanErrors | ForEach-Object {
        $sizeBytes += $_.Length
        if ($_.Extension -match '^\.csv.?$') { $csv++ }
        elseif ($_.Extension -ieq '.gz') { $gzip++ }
        else { $other++ }
    }
    if ($scanErrors.Count -gt 0) {
        Write-Warning "$($Directory.FullName): $($scanErrors.Count) scan error(s); count may be incomplete."
    }
    [pscustomobject]@{
        Folder = $Directory.Name
        CSV = $csv
        Gzip = $gzip
        Other = $other
        Total = $csv + $gzip + $other
        SizeBytes = $sizeBytes
        SizeGB = [math]::Round($sizeBytes / 1GB, 4)
        ScanErrors = $scanErrors.Count
    }
}

$results = @(
    # Root-level files have no signal folder, but include them so the grand total is complete.
    $rootCount = Get-LogFileCount -Directory $root -Recurse $false
    if ($rootCount.Total -gt 0 -or $rootCount.ScanErrors -gt 0) {
        $rootCount.Folder = '(root files)'
        $rootCount
    }
    Get-ChildItem -LiteralPath $root.FullName -Directory -Force | Sort-Object Name | ForEach-Object {
        Get-LogFileCount -Directory $_ -Recurse (-not $DirectOnly.IsPresent)
    }
)

# Apply the same order to the console and CSV report; break count ties by name.
$results = @($results | Sort-Object -Property @{Expression = 'Total'; Descending = $true}, Folder)

if ($CsvPath) {
    $results | Export-Csv -LiteralPath $CsvPath -NoTypeInformation -Encoding UTF8 -NoClobber
    Write-Host "Report saved: $CsvPath"
}

$results | Format-Table Folder, CSV, Gzip, Other, Total, @{
    Name = 'Size'
    Expression = {
        if ($_.SizeBytes -ge 1TB) { '{0:N2} TB' -f ($_.SizeBytes / 1TB) }
        elseif ($_.SizeBytes -ge 1GB) { '{0:N2} GB' -f ($_.SizeBytes / 1GB) }
        elseif ($_.SizeBytes -ge 1MB) { '{0:N2} MB' -f ($_.SizeBytes / 1MB) }
        elseif ($_.SizeBytes -ge 1KB) { '{0:N2} KB' -f ($_.SizeBytes / 1KB) }
        else { '{0:N0} B' -f $_.SizeBytes }
    }
}, ScanErrors -AutoSize
[long]$total = ($results | Measure-Object -Property Total -Sum).Sum
[long]$csvTotal = ($results | Measure-Object -Property CSV -Sum).Sum
[long]$gzipTotal = ($results | Measure-Object -Property Gzip -Sum).Sum
[long]$totalBytes = ($results | Measure-Object -Property SizeBytes -Sum).Sum
$folderResults = @($results | Where-Object { $_ -ne $rootCount })
$foldersWithFiles = @($folderResults | Where-Object { $_.Total -gt 0 }).Count
Write-Host ("TOTAL: {0:N0} files | CSV: {1:N0} | Gzip: {2:N0} | Other: {3:N0}" -f `
    $total, $csvTotal, $gzipTotal, ($total - $csvTotal - $gzipTotal))
Write-Host ('TOTAL SIZE: {0:N3} GB ({1:N0} bytes)' -f ($totalBytes / 1GB), $totalBytes)
Write-Host ('FOLDERS WITH FILES: {0:N0} of {1:N0} top-level folders' -f $foldersWithFiles, $folderResults.Count)
Write-Host 'Sizes are file lengths, not allocated disk space. Root files are excluded from the folder rollup.'
if ($DirectOnly) { Write-Host 'Scope: direct files only; deeper subfolders excluded.' }
else { Write-Host 'Scope: each folder includes all nested files.' }
