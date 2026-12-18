#!/usr/bin/env pwsh
# Starts the otomo server (port 5280) and the web UI dev server (port 5173) with hot reload.
# Usage: ./scripts/dev.ps1 [-NoWeb] [-NoServer] [-Postgres] [-Reset] [-RebuildSandbox]
#Requires -Version 7
[CmdletBinding()]
param(
    [switch]$NoWeb,
    [switch]$NoServer,
    [switch]$Postgres,
    [switch]$Reset,
    [switch]$RebuildSandbox
)
$ErrorActionPreference = 'Stop'
$Root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $Root

function Row($name, $color, $state, $detail) {
    Write-Host ('  {0,-10} ' -f $name) -NoNewline
    Write-Host ('{0,-8} ' -f $state) -ForegroundColor $color -NoNewline
    Write-Host $detail
}
function Fail($message) { Write-Host $message -ForegroundColor Red; exit 1 }

# --- 1. Prerequisites -------------------------------------------------------
Write-Host 'Checking prerequisites'
$dockerOk = $false

$dotnetVersion = (& dotnet --version 2>$null)
if ($LASTEXITCODE -eq 0) { Row '.NET SDK' Green 'ok' $dotnetVersion }
else { Row '.NET SDK' Red 'missing' 'need the SDK pinned in global.json'; Fail 'Install the .NET SDK from https://dot.net (version in global.json).' }

$nodeVersion = (& node --version 2>$null)
if ($LASTEXITCODE -ne 0) { Row 'Node.js' Red 'missing' ''; Fail 'Install Node.js 22 or newer from https://nodejs.org.' }
if ([int]($nodeVersion.TrimStart('v').Split('.')[0]) -lt 22) { Row 'Node.js' Red 'too old' "$nodeVersion (need 22+)"; Fail 'Install Node.js 22 or newer.' }
Row 'Node.js' Green 'ok' $nodeVersion

$npmVersion = (& npm --version 2>$null)
if ($LASTEXITCODE -eq 0) { Row 'npm' Green 'ok' $npmVersion } else { Row 'npm' Red 'missing' ''; Fail 'npm ships with Node.js; reinstall Node.js.' }

& docker info *> $null
if ($LASTEXITCODE -eq 0) { $dockerOk = $true; Row 'Docker' Green 'ok' (& docker version --format '{{.Server.Version}}') }
else { Row 'Docker' Yellow 'warning' 'not reachable: sandboxes disabled'; $env:OTOMO__SANDBOX__PROVIDER = 'None' }
Write-Host ''

# --- 2. Web dependencies ----------------------------------------------------
if (-not $NoWeb) {
    $lock = Join-Path $Root 'web/package-lock.json'
    $installed = Join-Path $Root 'web/node_modules/.package-lock.json'
    if (-not (Test-Path $installed) -or (Get-Item $lock).LastWriteTime -gt (Get-Item $installed).LastWriteTime) {
        Write-Host 'Installing web dependencies'
        & npm --prefix web install
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

# --- 3. Sandbox images ------------------------------------------------------
if ($dockerOk -and (Test-Path 'sandbox/images/base/Dockerfile') -and (Test-Path 'sandbox/images/full/Dockerfile')) {
    & docker image inspect otomo-sandbox-full:dev *> $null
    if ($RebuildSandbox -or $LASTEXITCODE -ne 0) {
        Write-Host 'Building sandbox images'
        & docker build -t otomo-sandbox-base:dev sandbox/images/base
        & docker build -f sandbox/images/full/Dockerfile -t otomo-sandbox-full:dev --build-arg BASE_IMAGE=otomo-sandbox-base:dev .
    }
    $env:OTOMO__SANDBOX__BASEIMAGE = 'otomo-sandbox-full:dev'
}

# --- 4. PostgreSQL ----------------------------------------------------------
if ($Postgres) {
    if (-not $dockerOk) { Fail '-Postgres needs Docker.' }
    Write-Host 'Starting PostgreSQL'
    & docker compose -f docker-compose.dev.yml up -d --wait postgres
    $env:OTOMO__DATABASE__PROVIDER = 'Postgres'
    $env:OTOMO__DATABASE__CONNECTIONSTRING = 'Host=127.0.0.1;Port=5432;Database=otomo;Username=otomo;Password=otomo-dev'
}

# --- 5. Reset ---------------------------------------------------------------
if ($Reset) {
    $answer = Read-Host 'Delete ./.data (database, blobs, keys)? [y/N]'
    if ($answer -match '^[Yy]$') { Remove-Item -Recurse -Force (Join-Path $Root '.data') -ErrorAction SilentlyContinue; Write-Host 'Deleted .data' }
    else { Write-Host 'Kept .data' }
}

# --- 6. Environment ---------------------------------------------------------
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:OTOMO__DATADIR = Join-Path $Root '.data'
$env:OTOMO__URLS = 'http://127.0.0.1:5280'
$env:DOTNET_WATCH_RESTART_ON_RUDE_EDIT = '1'

# --- 7. Start ---------------------------------------------------------------
$jobs = @()
if (-not $NoServer) {
    $jobs += Start-ThreadJob -Name server -ScriptBlock {
        Set-Location $using:Root
        & dotnet watch --project src/Otomo.Server.Host --no-hot-reload 2>&1 | ForEach-Object { "[server] $_" }
    }
}
if (-not $NoWeb) {
    $jobs += Start-ThreadJob -Name web -ScriptBlock {
        Set-Location $using:Root
        & npm --prefix web run dev 2>&1 | ForEach-Object { "[web] $_" }
    }
}
if ($jobs.Count -eq 0) { Write-Host 'Nothing to start.'; exit 0 }

$announced = $false
try {
    while ($true) {
        foreach ($job in $jobs) {
            Receive-Job $job | ForEach-Object {
                $color = if ($_ -like '[server]*') { 'Blue' } else { 'Magenta' }
                Write-Host $_ -ForegroundColor $color
            }
        }
        if (-not $announced) {
            $serverUp = $NoServer -or (Test-Connection 127.0.0.1 -TcpPort 5280 -Quiet)
            $webUp = $NoWeb -or (Test-Connection 127.0.0.1 -TcpPort 5173 -Quiet)
            if ($serverUp -and $webUp) {
                Write-Host ''
                Write-Host 'otomo is running  UI: http://localhost:5173  API: http://127.0.0.1:5280  API docs: http://127.0.0.1:5280/api/docs' -ForegroundColor Green
                Write-Host ''
                $announced = $true
            }
        }
        $finished = $jobs | Where-Object { $_.State -ne 'Running' } | Select-Object -First 1
        if ($finished) {
            Receive-Job $finished | ForEach-Object { Write-Host $_ }
            exit $(if ($finished.State -eq 'Completed') { 0 } else { 1 })
        }
        Start-Sleep -Milliseconds 300
    }
}
finally {
    # Ctrl+C lands here: stop both children (and their process trees).
    Get-Process -Name dotnet, node -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match 'Otomo.Server.Host|vite' } |
        Stop-Process -Force -ErrorAction SilentlyContinue
    $jobs | Remove-Job -Force -ErrorAction SilentlyContinue
}
