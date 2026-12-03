#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Stops and removes the SolarEdgeUploader service. Leaves the config, tokens and data in place.
#>
param(
    [string]$ServiceName = 'SolarEdgeUploader'
)
$ErrorActionPreference = 'Stop'

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $service) {
    Write-Host "Service $ServiceName is not installed."
    return
}

if ($service.Status -ne 'Stopped') { Stop-Service -Name $ServiceName }
sc.exe delete $ServiceName | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Removing service $ServiceName failed (sc.exe exit code $LASTEXITCODE)." }
Write-Host "Removed service $ServiceName."
