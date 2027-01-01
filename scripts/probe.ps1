<#
.SYNOPSIS
    Client CLI for the X-Files live HTTP diagnostic probe & control harness (TCP port 8765).
.DESCRIPTION
    Talks directly to a running X-Files UWP instance on Xbox (reads XBOX_IP from .env by default)
    or local PC (-Local / -Url http://127.0.0.1:8765). Works without Device Portal.
.EXAMPLE
    pwsh -NoProfile -File scripts/probe.ps1 status
    pwsh -NoProfile -File scripts/probe.ps1 entries
    pwsh -NoProfile -File scripts/probe.ps1 logs -Tail 120
    pwsh -NoProfile -File scripts/probe.ps1 screenshot -Out logs/shot.png
    pwsh -NoProfile -File scripts/probe.ps1 key -Name a
    pwsh -NoProfile -File scripts/probe.ps1 input -Seq "down:120,a:150,x:500"
    pwsh -NoProfile -File scripts/probe.ps1 select -Name "Andor"
    pwsh -NoProfile -File scripts/probe.ps1 action -Name about
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('status', 'entries', 'logs', 'screenshot', 'key', 'input', 'select', 'action')]
    [string]$Command = 'status',

    [string]$Url = '',
    [switch]$Local,

    [int]$Tail = 120,
    [long]$Since = -1,
    [string]$Out = '',

    [string]$Name = '',
    [int]$Index = -1,
    [string]$Seq = '',

    [int]$TimeoutSec = 5
)

$ErrorActionPreference = 'Stop'

if (-not $Url) {
    if ($Local) {
        $Url = 'http://127.0.0.1:8765'
    } else {
        $root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
        $envFile = Join-Path $root '.env'
        $ip = $env:XBOX_IP
        if (-not $ip -and (Test-Path $envFile)) {
            foreach ($line in Get-Content $envFile) {
                if ($line -match '^\s*XBOX_IP\s*=\s*(.+?)\s*$') {
                    $ip = $Matches[1].Trim().Trim('"').Trim("'")
                    break
                }
            }
        }
        $Url = if ($ip) { "http://${ip}:8765" } else { 'http://127.0.0.1:8765' }
    }
}

$base = $Url.TrimEnd('/')

function Invoke-ProbeGet([string]$Path) {
    return Invoke-RestMethod -Uri "$base$Path" -Method Get -TimeoutSec $TimeoutSec
}

function Invoke-ProbeControl([string]$Path) {
    return Invoke-RestMethod -Uri "$base$Path" -Method Post `
        -Headers @{ 'X-XFiles-Control' = '1' } -TimeoutSec $TimeoutSec
}

switch ($Command) {
    'status' {
        Invoke-ProbeGet '/status' | ConvertTo-Json -Depth 6
    }
    'entries' {
        Invoke-ProbeGet '/entries' | ConvertTo-Json -Depth 4
    }
    'logs' {
        $q = if ($Since -ge 0) { "?since=$Since" } else { "?tail=$Tail" }
        $resp = Invoke-WebRequest -Uri "$base/logs$q" -Method Get -TimeoutSec $TimeoutSec
        if ($Out) {
            $dir = Split-Path -Parent $Out
            if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            [IO.File]::WriteAllText($Out, $resp.Content)
            Write-Host "Saved logs -> $Out (X-Log-Size: $($resp.Headers['X-Log-Size']))" -ForegroundColor Green
        } else {
            Write-Output $resp.Content
        }
    }
    'screenshot' {
        if (-not $Out) { $Out = Join-Path (Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..')).Path 'logs') 'probe-screenshot.png' }
        $dir = Split-Path -Parent $Out
        if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        Invoke-WebRequest -Uri "$base/screenshot" -Method Get -TimeoutSec $TimeoutSec -OutFile $Out | Out-Null
        Write-Host "Saved screenshot -> $Out" -ForegroundColor Green
    }
    'key' {
        if (-not $Name) { throw 'Provide -Name (up, down, left, right, a, b, x, y, start, view, lb, rb, lt, rt).' }
        $enc = [Uri]::EscapeDataString($Name)
        Invoke-ProbeControl "/key?name=$enc" | ConvertTo-Json -Depth 6
    }
    'input' {
        if (-not $Seq) { throw 'Provide -Seq (e.g. "down:120,a:150,x:500").' }
        $enc = [Uri]::EscapeDataString($Seq)
        Invoke-ProbeControl "/input?seq=$enc" | ConvertTo-Json -Depth 6
    }
    'select' {
        if ($Index -ge 0) {
            Invoke-ProbeControl "/select?index=$Index" | ConvertTo-Json -Depth 6
        } elseif ($Name) {
            $enc = [Uri]::EscapeDataString($Name)
            Invoke-ProbeControl "/select?name=$enc" | ConvertTo-Json -Depth 6
        } else {
            throw 'Provide -Index <n> or -Name <substring>.'
        }
    }
    'action' {
        if (-not $Name) { throw 'Provide -Name (menu, about, logs, stop-player, close-fullscreen, refresh).' }
        $enc = [Uri]::EscapeDataString($Name)
        Invoke-ProbeControl "/action?name=$enc" | ConvertTo-Json -Depth 6
    }
}
