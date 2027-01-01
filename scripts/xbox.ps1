<#
.SYNOPSIS
    Queries and controls X-Files on an Xbox in Dev Mode via Device Portal (:11443).

.DESCRIPTION
    Reads XBOX_IP, XBOX_PORT (default 11443), XBOX_USER, and XBOX_PASS from .env
    at the repo root (falls back to DEV_PORTAL_USER / DEV_PORTAL_PASS), or accepts
    -XboxIp / -PortalPort / -User / -Pass directly.

.EXAMPLE
    pwsh -NoProfile -File scripts/xbox.ps1
    pwsh -NoProfile -File scripts/xbox.ps1 -Action status
    pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -Lines 200
    pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -List
    pwsh -NoProfile -File scripts/xbox.ps1 -Action probe -ProbeAction settings
    pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -Out logs/xbox-xfiles.log
    pwsh -NoProfile -File scripts/xbox.ps1 -Action launch
    pwsh -NoProfile -File scripts/xbox.ps1 -Action stop
    pwsh -NoProfile -File scripts/xbox.ps1 -Action liberate
    pwsh -NoProfile -File scripts/xbox.ps1 -Action liberate -Check
#>
[CmdletBinding()]
param(
    [ValidateSet('status', 'logs', 'probe', 'launch', 'stop', 'uninstall', 'liberate', 'screenshot')]
    [string]$Action = 'status',
    [ValidateSet('state', 'menu', 'settings', 'app-data', 'select-audio', 'play', 'fullscreen', 'next', 'previous', 'back')]
    [string]$ProbeAction = 'state',
    [int]$Lines = 150,
    [string]$File = 'xfiles.log',
    [string]$Out = '',
    [switch]$List,
    [switch]$Check,
    [switch]$Undo,
    [string]$XboxIp = $env:XBOX_IP,
    [int]$PortalPort = 11443,
    [string]$User = $env:XBOX_USER,
    [string]$Pass = $env:XBOX_PASS
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$envFile = Join-Path $root '.env'
$devUser = ''
$devPass = ''
if (Test-Path $envFile) {
    foreach ($line in Get-Content $envFile) {
        if ($line -match '^\s*([^#=]+?)\s*=\s*(.*)\s*$') {
            $k = $Matches[1].Trim()
            $v = $Matches[2].Trim().Trim('"').Trim("'")
            if ($k -eq 'XBOX_IP' -and -not $XboxIp) { $XboxIp = $v }
            if ($k -eq 'XBOX_PORT' -and $v -and -not $PSBoundParameters.ContainsKey('PortalPort')) { $PortalPort = [int]$v }
            if ($k -eq 'XBOX_USER' -and -not $User) { $User = $v }
            if ($k -eq 'XBOX_PASS' -and -not $Pass) { $Pass = $v }
            if ($k -eq 'DEV_PORTAL_USER' -and -not $devUser) { $devUser = $v }
            if ($k -eq 'DEV_PORTAL_PASS' -and -not $devPass) { $devPass = $v }
        }
    }
}
if (-not $User -and $devUser) { $User = $devUser }
if (-not $Pass -and $devPass) { $Pass = $devPass }
if (-not $XboxIp) { throw 'Provide -XboxIp or set XBOX_IP in .env' }

$base = "https://${XboxIp}:${PortalPort}"
$auth = if ($User) { @('-u', "${User}:${Pass}") } else { @() }

function Get-CsrfArgs {
    $hdr = (& curl.exe -s -k --connect-timeout 10 @auth -D - -o NUL "$base/api/os/info") -join "`n"
    if ($hdr -notmatch 'HTTP/[\d.]+\s+200') {
        throw "Failed to reach Device Portal at $base."
    }
    if ($hdr -match 'CSRF-Token=([^;\r\n]+)') {
        return @('-H', "X-CSRF-Token: $($Matches[1])", '-H', "Cookie: CSRF-Token=$($Matches[1])")
    }
    return @()
}

function Get-XFilesPackage {
    $json = ((& curl.exe -s -k --connect-timeout 10 @auth "$base/api/app/packagemanager/packages") -join "`n") | ConvertFrom-Json
    return $json.InstalledPackages | Where-Object {
        ($null -ne $_.PSObject.Properties['PackageFullName'] -and $_.PackageFullName -like 'XFiles.Xbox_*') -or
        ($null -ne $_.PSObject.Properties['PackageFamilyName'] -and $_.PackageFamilyName -like 'XFiles.Xbox*')
    } | Select-Object -First 1
}

function Get-RealPfn($pkg) {
    if ($null -ne $pkg.PSObject.Properties['PackageRelativeId'] -and $pkg.PackageRelativeId -match '^([^!]+)!') {
        return $Matches[1]
    }
    return $pkg.PackageFamilyName
}

switch ($Action) {
    'status' {
        $os = ((& curl.exe -s -k --connect-timeout 10 @auth "$base/api/os/info") -join "`n") | ConvertFrom-Json
        $platform = if ($null -ne $os.PSObject.Properties['Platform']) { $os.Platform }
                    elseif ($null -ne $os.PSObject.Properties['PlatformName']) { $os.PlatformName }
                    else { 'Xbox' }
        Write-Host "=== Xbox ($base) ===" -ForegroundColor Cyan
        Write-Host "  Device : $($os.ComputerName) ($platform)"
        Write-Host "  OS     : $($os.OsEdition) $($os.OsVersion)"

        $pkg = Get-XFilesPackage
        Write-Host "`n=== X-Files Package ===" -ForegroundColor Cyan
        if ($pkg) {
            Write-Host "  FullName   : $($pkg.PackageFullName)" -ForegroundColor Green
            Write-Host "  PFN        : $(Get-RealPfn $pkg)"
            Write-Host "  AppId      : $($pkg.PackageRelativeId)"
        } else {
            Write-Host "  Not installed." -ForegroundColor Yellow
        }

        Write-Host "`n=== Process ===" -ForegroundColor Cyan
        $procs = (((& curl.exe -s -k --connect-timeout 10 @auth "$base/api/resourcemanager/processes") -join "`n") | ConvertFrom-Json).Processes
        $running = @($procs | Where-Object {
            ($null -ne $_.PSObject.Properties['PackageFullName'] -and $_.PackageFullName -like 'XFiles.Xbox_*') -or
            ($null -ne $_.PSObject.Properties['ImageName'] -and $_.ImageName -eq 'XFiles.exe')
        })
        if ($running.Count -gt 0) {
            foreach ($p in $running) {
                $wsBytes = if ($null -ne $p.PSObject.Properties['WorkingSetSize']) { $p.WorkingSetSize }
                           elseif ($null -ne $p.PSObject.Properties['WorkingSet']) { $p.WorkingSet }
                           else { 0 }
                $privBytes = if ($null -ne $p.PSObject.Properties['PrivateWorkingSet']) { $p.PrivateWorkingSet } else { 0 }
                $wsMb = [math]::Round($wsBytes / 1MB, 1)
                $privMb = [math]::Round($privBytes / 1MB, 1)
                Write-Host "  RUNNING PID=$($p.ProcessId) Image=$($p.ImageName) WorkingSet=${wsMb}MB Private=${privMb}MB" -ForegroundColor Green
            }
        } else {
            Write-Host "  Not running." -ForegroundColor DarkGray
        }
    }

    'logs' {
        $pkg = Get-XFilesPackage
        if (-not $pkg) { throw 'XFiles.Xbox is not installed on the console.' }
        $pfnEnc = [Uri]::EscapeDataString($pkg.PackageFullName)
        $pathEnc = [Uri]::EscapeDataString('\LocalState\logs')

        if ($List) {
            $url = "$base/api/filesystem/apps/files?knownfolderid=LocalAppData&packagefullname=$pfnEnc&path=$pathEnc"
            $res = ((& curl.exe -s -k @auth $url) -join "`n") | ConvertFrom-Json
            Write-Host "=== LocalState\logs ($($pkg.PackageFullName)) ===" -ForegroundColor Cyan
            foreach ($item in $res.Items) {
                $kb = [math]::Round($item.FileSize / 1KB, 1)
                Write-Host ("  {0,-42} {1,8} KB" -f $item.Name, $kb)
            }
            break
        }

        $fileEnc = [Uri]::EscapeDataString($File)
        $url = "$base/api/filesystem/apps/file?knownfolderid=LocalAppData&filename=$fileEnc&packagefullname=$pfnEnc&path=$pathEnc"
        if ($Out) {
            $dir = Split-Path -Parent $Out
            if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            $code = & curl.exe -s -k -w '%{http_code}' @auth -o $Out $url
            if ($code -ne '200') { throw "Failed to download $File (HTTP $code)" }
            $len = (Get-Item $Out).Length
            Write-Host "Saved $File -> $Out ($len B)" -ForegroundColor Green
        } else {
            $tmp = [IO.Path]::GetTempFileName()
            try {
                $code = & curl.exe -s -k -w '%{http_code}' @auth -o $tmp $url
                if ($code -ne '200') { throw "Failed to download $File (HTTP $code). Use -List to inspect available logs." }
                $content = Get-Content -Path $tmp -Tail $Lines
                Write-Host "=== $File (last $Lines lines) ===" -ForegroundColor Cyan
                $content | ForEach-Object { Write-Output $_ }
            } finally {
                Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            }
        }
    }

    'probe' {
        $pkg = Get-XFilesPackage
        if (-not $pkg) { throw 'XFiles.Xbox is not installed on the console.' }
        $csrfArgs = Get-CsrfArgs
        $pfnEnc = [Uri]::EscapeDataString($pkg.PackageFullName)
        $pathEnc = [Uri]::EscapeDataString('\LocalState')
        $filesUrl = "$base/api/filesystem/apps/file?knownfolderid=LocalAppData&packagefullname=$pfnEnc&path=$pathEnc"
        $id = [Guid]::NewGuid().ToString('N')
        $request = [IO.Path]::GetTempFileName()
        try {
            @{ id = $id; action = $ProbeAction } | ConvertTo-Json -Compress |
                Set-Content -LiteralPath $request -Encoding utf8NoBOM
            $code = & curl.exe -s -k --max-time 8 -w '%{http_code}' @auth @csrfArgs -o NUL `
                -F "file=@$request;filename=probe-request.json;type=application/json" "$filesUrl&extract=false"
            if ($code -notmatch '^20[014]$') { throw "Probe upload failed (HTTP $code)." }
            $deadline = (Get-Date).AddSeconds(25)
            do {
                $raw = (& curl.exe -s -k --fail --max-time 3 @auth "$filesUrl&filename=probe-response.json") -join "`n"
                if ($LASTEXITCODE -eq 0 -and $raw) {
                    $response = try { $raw | ConvertFrom-Json } catch { $null }
                    if ($response -and $response.id -eq $id) {
                        $response | ConvertTo-Json -Compress
                        return
                    }
                }
                Start-Sleep -Milliseconds 250
            } while ((Get-Date) -lt $deadline)
            throw 'Probe did not answer. Check that the Debug build is installed and in the foreground.'
        } finally {
            Remove-Item -LiteralPath $request -ErrorAction SilentlyContinue
        }
    }

    'launch' {
        $pkg = Get-XFilesPackage
        if (-not $pkg) { throw 'XFiles.Xbox is not installed on the console.' }
        $csrfArgs = Get-CsrfArgs
        $appId = [Uri]::EscapeDataString([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($pkg.PackageRelativeId)))
        $pfn = [Uri]::EscapeDataString([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($pkg.PackageFullName)))
        $out = (& curl.exe -s -k -w "`nHTTP_CODE:%{http_code}" @auth @csrfArgs -H 'Content-Length: 0' -X POST "$base/api/taskmanager/app?appid=$appId&package=$pfn") -join "`n"
        if ($out -notmatch 'HTTP_CODE:20[024]') {
            throw "Launch failed: $($out.Trim())"
        }
        Write-Host "Launched: $($pkg.PackageFullName)" -ForegroundColor Green
    }

    'screenshot' {
        if (-not $Out) { $Out = Join-Path (Join-Path $root 'logs') 'xbox-screenshot.png' }
        $dir = Split-Path -Parent $Out
        if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        $code = & curl.exe -s -k -w '%{http_code}' @auth -o $Out "$base/ext/screenshot?download=true&hdr=false"
        if ($code -ne '200') { throw "Screenshot failed (HTTP $code)." }
        Write-Host "Saved screenshot -> $Out" -ForegroundColor Green
    }

    'stop' {
        $pkg = Get-XFilesPackage
        if (-not $pkg) { throw 'XFiles.Xbox is not installed on the console.' }
        $csrfArgs = Get-CsrfArgs
        $pfn = [Uri]::EscapeDataString([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($pkg.PackageFullName)))
        & curl.exe -s -k @auth @csrfArgs -X DELETE "$base/api/taskmanager/app?package=$pfn" | Out-Null
        Write-Host "Stopped: $($pkg.PackageFullName)" -ForegroundColor Green
    }

    'uninstall' {
        $pkg = Get-XFilesPackage
        if (-not $pkg) { Write-Host 'XFiles.Xbox is not installed.' -ForegroundColor Yellow; break }
        $csrfArgs = Get-CsrfArgs
        $pfn = [Uri]::EscapeDataString($pkg.PackageFullName)
        $out = (& curl.exe -s -k -w "`nHTTP_CODE:%{http_code}" @auth @csrfArgs -X DELETE "$base/api/app/packagemanager/package?package=$pfn") -join "`n"
        if ($out -notmatch 'HTTP_CODE:20[024]') { throw "Uninstall failed: $out" }
        Write-Host "Uninstalled: $($pkg.PackageFullName)" -ForegroundColor Green
    }

    'liberate' {
        $pkg = Get-XFilesPackage
        $libArgs = @{
            Ip         = $XboxIp
            PortalPort = $PortalPort
            User       = $User
            Pass       = $Pass
        }
        if ($pkg) { $libArgs['Pfn'] = Get-RealPfn $pkg }
        if ($Check) { $libArgs['Check'] = $true }
        if ($Undo) { $libArgs['Undo'] = $true }
        & (Join-Path $root 'tools\liberate-loopback.ps1') @libArgs
    }
}
