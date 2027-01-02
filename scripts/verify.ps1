# WAIT (w8) local verification: tests, NativeAOT publish (zero IL warnings), CLI smoke checks.
# Usage: pwsh -NoProfile -File scripts/verify.ps1
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    Write-Host '== dotnet test'
    dotnet test WAIT.slnx -v q --nologo --logger "console;verbosity=minimal"
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }

    Write-Host '== dotnet publish (NativeAOT win-x64)'
    # Publish to a verification-only directory so the smoke run never overwrites the exe in use
    # (out/win-x64 is the user's installed build, often locked by a running w8 session).
    $publishDir = 'out/verify/win-x64'
    $publishLog = & dotnet publish src/Wait.Cli/Wait.Cli.csproj -c Release -r win-x64 -o $publishDir --nologo 2>&1
    $publishExit = $LASTEXITCODE
    $publishLog | ForEach-Object { $_ | Write-Host }
    if ($publishExit -ne 0) { throw "dotnet publish failed ($publishExit)" }
    # IL2xxx/IL3xxx are failures unless they originate from Jint's own internals
    # (Jint 4.19.0 has no AOT feature switch for its unused CLR interop paths).
    # Allowed: Jint.dll trim/AOT assembly warnings (IL2104/IL3053) and ILC IL2026 inside Jint.*.
    $allowedJintIl = '(?i)(?:jint\.dll\s*:\s*warning\s+IL(?:2104|3053|2026)|ILC\s*:.*IL2026:\s*Jint\.)'
    $ilWarnings = $publishLog | Select-String -Pattern '\b(IL2|IL3)\d{3}\b'
    $blockingIl = $ilWarnings | Where-Object { $_.Line -notmatch $allowedJintIl }
    if ($blockingIl) { throw "NativeAOT/trimming warnings found:`n$($blockingIl -join "`n")" }
    if ($ilWarnings) { Write-Host "allowed Jint-internal IL warnings: $($ilWarnings.Count)" }

    $exe = Join-Path $repo (Join-Path $publishDir 'w8.exe')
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
