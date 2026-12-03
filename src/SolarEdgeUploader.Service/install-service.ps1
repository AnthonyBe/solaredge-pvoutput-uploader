#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs SolarEdgeUploader.exe as an auto-start Windows service.
.DESCRIPTION
  Run 'SolarEdgeUploader.exe authorize' and 'SolarEdgeUploader.exe test' first.
.EXAMPLE
  .\install-service.ps1
#>
param(
    [string]$ServiceName = 'SolarEdgeUploader'
)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'SolarEdgeUploader.exe'
$config = Join-Path $PSScriptRoot 'uploader.json'

if (-not (Test-Path $exe)) { throw "SolarEdgeUploader.exe not found in $PSScriptRoot" }
if (-not (Test-Path $config)) { throw "uploader.json not found. Copy uploader.sample.json to uploader.json and edit it." }

& $exe validate
if ($LASTEXITCODE -ne 0) { throw 'Fix the configuration errors above, then run this script again.' }

# The config holds the SolarEdge client secret and PVOutput API key; the data folder holds the (encrypted) tokens.
icacls $config /inheritance:r /grant:r 'BUILTIN\Administrators:F' 'NT AUTHORITY\SYSTEM:F' | Out-Null
$dataDir = (Get-Content $config -Raw | ConvertFrom-Json).DataDirectory
if (-not $dataDir) { $dataDir = 'C:\ProgramData\SolarEdgeUploader' }
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
icacls $dataDir /inheritance:r /grant:r 'BUILTIN\Administrators:(OI)(CI)F' 'NT AUTHORITY\SYSTEM:(OI)(CI)F' | Out-Null

if (-not (Test-Path (Join-Path $dataDir 'tokens.dat'))) {
    Write-Warning "No SolarEdge authorisation yet. Run '.\SolarEdgeUploader.exe authorize' before starting the service."
}

if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host "Service $ServiceName already exists; updating binary path."
    Stop-Service $ServiceName -ErrorAction SilentlyContinue
    sc.exe config $ServiceName binPath= "`"$exe`"" start= delayed-auto | Out-Null
} else {
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName 'SolarEdge PVOutput Uploader' `
        -Description 'Uploads SolarEdge (Monitoring API v2) generation data to pvoutput.org' -StartupType AutomaticDelayedStart | Out-Null
}
# Restart automatically after a crash: 1 min, 1 min, 5 min; reset the count after a day.
sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null

Start-Service $ServiceName
Get-Service $ServiceName | Format-Table Name, Status, StartType
