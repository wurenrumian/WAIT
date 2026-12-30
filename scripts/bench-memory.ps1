#requires -Version 7.0
<#
.SYNOPSIS
    Runs the four WAIT (w8) memory benchmark scenarios, each in its own process,
    prints a human-readable table and writes the merged JSON report.
.EXAMPLE
    pwsh -NoProfile -File scripts/bench-memory.ps1
.EXAMPLE
    pwsh -NoProfile -File scripts/bench-memory.ps1 -Exe out/win-x64/w8.exe -OutFile tmp/experiments/EXP-0001-memory-bench/baseline.json
#>
[CmdletBinding()]
param(
    [string]$Exe = 'out/win-x64/w8.exe',
    [string]$OutFile = 'tmp/experiments/EXP-0001-memory-bench/baseline.json',
    [switch]$Quick
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$exePath = if ([System.IO.Path]::IsPathRooted($Exe)) { $Exe } else { Join-Path $repo $Exe }
if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
    Write-Host "missing executable: $exePath"
    Write-Host 'publish it first: dotnet publish -c Release -r win-x64 -o out/win-x64'
    exit 1
}

$outPath = if ([System.IO.Path]::IsPathRooted($OutFile)) { $OutFile } else { Join-Path $repo $OutFile }
$scenarios = @('idle', 'text', 'images', 'codemode')
$results = [System.Collections.Generic.List[object]]::new()
$failed = $false

foreach ($scenario in $scenarios) {
    $cliArgs = @('bench', $scenario, '--json')
    if ($Quick) { $cliArgs += '--quick' }

    $lines = & $exePath @cliArgs
    $exit = $LASTEXITCODE
    $text = (@($lines) -join "`n").Trim()

    $parsed = $null
    if ($text) {
        try { $parsed = $text | ConvertFrom-Json -ErrorAction Stop } catch { $parsed = $null }
    }

    if ($null -eq $parsed) {
        Write-Host "scenario ${scenario}: invalid JSON output (exit $exit)"
        if ($text) { Write-Host $text }
        $parsed = [pscustomobject]@{
            scenario        = $scenario
            status          = 'failed'
            reason          = "exit $exit; invalid JSON output"
            workingSetMb    = 0.0
            peakWorkingSetMb = 0.0
            privateMb       = 0.0
            managedHeapMb   = 0.0
            gcCommittedMb   = 0.0
            durationMs      = 0
            metrics         = [pscustomobject]@{}
            budgetMb        = 0
            pass            = $false
        }
    }
    elseif ($exit -ne 0 -and $parsed.pass) {
        $parsed.pass = $false
        $parsed.status = 'failed'
        $parsed.reason = "exit $exit despite pass=true"
    }

    $results.Add($parsed)
    if (-not [bool]$parsed.pass) { $failed = $true }
}

$invariant = [System.Globalization.CultureInfo]::InvariantCulture
$table = foreach ($r in $results) {
    [pscustomobject]@{
        scenario  = $r.scenario
        status    = $r.status
        'WS MB'   = ([double]$r.workingSetMb).ToString('F2', $invariant)
        'Peak MB' = ([double]$r.peakWorkingSetMb).ToString('F2', $invariant)
        'Priv MB' = ([double]$r.privateMb).ToString('F2', $invariant)
        'Heap MB' = ([double]$r.managedHeapMb).ToString('F2', $invariant)
        'Budget'  = $r.budgetMb
        pass      = [bool]$r.pass
    }
}
$table | Format-Table -AutoSize | Out-String | Write-Host

$merged = [ordered]@{
    generatedAt = (Get-Date).ToUniversalTime().ToString('o', $invariant)
    exe         = $exePath
    quick       = [bool]$Quick
    scenarios   = @($results)
}

$json = $merged | ConvertTo-Json -Depth 12
$outDir = Split-Path -Parent $outPath
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($outPath, $json + [Environment]::NewLine, $utf8NoBom)
Write-Host "wrote $outPath"

if ($failed) { exit 1 }
exit 0
