# Build Windows Inno Setup installer (.exe) and portable zip for WAIT (w8).
# Usage: pwsh -NoProfile -File scripts/build-win-setup.ps1 [-Version 1.0.0] [-BinaryPath out/verify/win-x64/w8.exe] [-OutputDir out/release]
param(
    [string]$Version = '1.0.0',
    [string]$BinaryPath = '',
    [string]$OutputDir = 'out/release'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    $cleanVersion = $Version.TrimStart('v')
    if ([string]::IsNullOrWhiteSpace($BinaryPath)) {
        $publishDir = 'out/verify/win-x64'
        Write-Host "== dotnet publish (NativeAOT win-x64 v$cleanVersion)"
        & dotnet publish src/Wait.Cli/Wait.Cli.csproj -c Release -r win-x64 -o $publishDir -p:Version=$cleanVersion --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
        $BinaryPath = Join-Path $publishDir 'w8.exe'
    }

    $fullBinary = (Resolve-Path $BinaryPath).Path
    $fullOutput = Join-Path $repo $OutputDir
    New-Item -ItemType Directory -Force -Path $fullOutput | Out-Null

    $iscc = Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $iscc) {
        $defaultIscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
        if (Test-Path $defaultIscc) { $iscc = $defaultIscc }
    }
    if (-not $iscc) {
        throw "Inno Setup 6 (iscc) was not found. Install Inno Setup 6 or run on GitHub Actions windows-latest."
    }

    $issFile = Join-Path $repo 'packaging/windows/wait.iss'
    Write-Host "== iscc $issFile (v$cleanVersion)"
    & $iscc "/DMyAppVersion=$cleanVersion" "/DMyBinaryPath=$fullBinary" "/DMyOutputDir=$fullOutput" $issFile
    if ($LASTEXITCODE -ne 0) { throw "iscc failed ($LASTEXITCODE)" }

    $setupExe = Join-Path $fullOutput "wait-setup-v$cleanVersion-win-x64.exe"
    if (-not (Test-Path $setupExe)) { throw "Expected setup exe not found: $setupExe" }

    $zipPath = Join-Path $fullOutput "wait-v$cleanVersion-win-x64.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path @($fullBinary, (Join-Path $repo 'LICENSE')) -DestinationPath $zipPath

    Write-Host "Built:"
    Write-Host "  $setupExe"
    Write-Host "  $zipPath"
}
finally {
    Pop-Location
}
