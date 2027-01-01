param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [ValidateSet('x64')][string]$Platform = 'x64'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$sln = Join-Path $root 'XFiles.sln'

# Resolve signing cert thumbprint
$pfx = Join-Path $root 'certs\xfiles.pfx'
$thumbArg = @()
if (Test-Path $pfx) {
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($pfx, 'dev')
    $thumbArg = @("/p:PackageCertificateThumbprint=$($cert.Thumbprint)",
                   "/p:PackageCertificateKeyFile=$pfx",
                   "/p:PackageCertificatePassword=dev")
}

# Find MSBuild (prefer VS 2026 / highest installed version via vswhere)
$msbuild = $null
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $vs = & $vswhere -all -products * -requires Microsoft.Component.MSBuild -format json 2>$null |
        ConvertFrom-Json | Sort-Object { [version]$_.installationVersion } -Descending | Select-Object -First 1
    if ($vs) {
        $candidate = Join-Path $vs.installationPath 'MSBuild\Current\Bin\MSBuild.exe'
        if (Test-Path $candidate) { $msbuild = $candidate }
    }
}
if (-not $msbuild) {
    foreach ($fallback in @(
        "${env:ProgramFiles}\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\18\Professional\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\MSBuild.exe"
    )) {
        if (Test-Path $fallback) { $msbuild = $fallback; break }
    }
}
if (-not $msbuild -or -not (Test-Path $msbuild)) {
    Write-Error "MSBuild not found. Install Visual Studio 2026 with UWP tools."
    exit 1
}

Write-Host "MSBuild: $msbuild" -ForegroundColor DarkGray
Write-Host "Building $Configuration|$Platform ..." -ForegroundColor Cyan
& $msbuild $sln "/p:Configuration=$Configuration" "/p:Platform=$Platform" '/t:Build' '/m' '/v:minimal' @thumbArg

if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed."
    exit $LASTEXITCODE
}

Write-Host "Build succeeded." -ForegroundColor Green
