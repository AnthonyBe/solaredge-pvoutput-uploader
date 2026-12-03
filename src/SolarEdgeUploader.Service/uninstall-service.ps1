#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Stops and removes the SolarEdgeUploader service. Leaves the config, tokens and data in place.
#>
param(
    [string]$ServiceName = 'SolarEdgeUploader'
)
$ErrorActionPreference = 'Stop'
if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
    Stop-Service $ServiceName -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
    Write-Host "Removed service $ServiceName."
} else {
    Write-Host "Service $ServiceName is not installed."
}
