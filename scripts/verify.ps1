# WAIT (w8) local verification: tests, NativeAOT publish (zero IL warnings), CLI smoke checks.
# Usage: pwsh -NoProfile -File scripts/verify.ps1
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    Write-Host '== dotnet test'
    dotnet test Wait.slnx -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }

    Write-Host '== dotnet publish (NativeAOT win-x64)'
    $publishLog = & dotnet publish src/Wait.Cli/Wait.Cli.csproj -c Release -r win-x64 -o out/win-x64 --nologo 2>&1
    $publishExit = $LASTEXITCODE
    $publishLog | ForEach-Object { $_ | Write-Host }
    if ($publishExit -ne 0) { throw "dotnet publish failed ($publishExit)" }
    $ilWarnings = $publishLog | Select-String -Pattern '\b(IL2|IL3)\d{3}\b'
    if ($ilWarnings) { throw "NativeAOT/trimming warnings found:`n$($ilWarnings -join "`n")" }

    $exe = Join-Path $repo 'out/win-x64/w8.exe'
    if (-not (Test-Path $exe)) { throw "missing $exe" }

    Write-Host '== smoke: --version'
    & $exe --version
    if ($LASTEXITCODE -ne 0) { throw "--version failed" }

    Write-Host '== smoke: doctor'
    & $exe doctor
    if ($LASTEXITCODE -ne 0) { throw "doctor failed" }

    Write-Host '== smoke: memory --json'
    $memJson = & $exe memory --json
    if ($LASTEXITCODE -ne 0) { throw "memory --json failed" }
    $memJson | Write-Host
    $null = $memJson | ConvertFrom-Json

    Write-Host '== smoke: config schema'
    $schema = & $exe config schema
    if ($LASTEXITCODE -ne 0) { throw "config schema failed" }
    $null = $schema | ConvertFrom-Json

    Write-Host 'verify: OK'
}
finally {
    Pop-Location
}
