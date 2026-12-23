<#
.SYNOPSIS
  Installs the packaged zip the way the README does, and checks that the Windows service starts and keeps running.
.DESCRIPTION
  Runs in CI in Windows PowerShell 5.1, on x64 and on Windows 11 on Arm (where the x64 exe runs under emulation).
  Uses made-up credentials and unreachable .invalid addresses, so nothing is sent to SolarEdge or PVOutput.
#>
param([Parameter(Mandatory)][string]$ZipPath, [int]$WaitSeconds = 30)
$ErrorActionPreference = 'Stop'

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
    Write-Host "OK: $Message"
}

$app = 'C:\Program Files\SolarEdgeUploader'
$data = 'C:\ProgramData\SolarEdgeUploader'
$exe = Join-Path $app 'SolarEdgeUploader.exe'
Write-Host "OS architecture: $((Get-CimInstance Win32_OperatingSystem).OSArchitecture)"

Expand-Archive -LiteralPath $ZipPath -DestinationPath $app -Force

$config = Get-Content -LiteralPath (Join-Path $app 'uploader.sample.json') -Raw | ConvertFrom-Json
$config.SolarEdge.ClientId = 'ci-client'
$config.SolarEdge.ClientSecret = 'ci-secret'
$config.SolarEdge | Add-Member -NotePropertyName ApiBaseUrl -NotePropertyValue 'https://solaredge.invalid/v2'
$config.PvOutput.ApiKey = 'ci-key'
$config.PvOutput.DryRun = $true
$config.PvOutput | Add-Member -NotePropertyName ServiceUrl -NotePropertyValue 'https://pvoutput.invalid'
$json = $config | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $app 'uploader.json'), $json)   # UTF-8 without a BOM

# Stand in for 'authorize': made-up tokens, encrypted the way the program does it, so this also checks that it can
# decrypt them with DPAPI.
Add-Type -AssemblyName System.Security
$now = [DateTimeOffset]::UtcNow
$tokens = @{
    SiteId = 1234567; AccessToken = 'ci-access'; AccessTokenExpiresUtc = $now.AddHours(2).ToString('o')
    RefreshToken = 'ci-refresh'; RefreshTokenIssuedUtc = $now.ToString('o')
} | ConvertTo-Json
$utf8 = [System.Text.Encoding]::UTF8
$encrypted = [System.Security.Cryptography.ProtectedData]::Protect(
    $utf8.GetBytes($tokens), $utf8.GetBytes('SolarEdgeUploader/tokens/v1'), 'LocalMachine')
New-Item -ItemType Directory -Force -Path $data | Out-Null
[System.IO.File]::WriteAllBytes((Join-Path $data 'tokens.dat'), $encrypted)

& (Join-Path $app 'install-service.ps1')
Start-Sleep -Seconds $WaitSeconds

$log = Get-ChildItem -LiteralPath (Join-Path $data 'logs') -Filter 'uploader-*.log' -ErrorAction SilentlyContinue |
    Get-Content -Encoding UTF8
Write-Host '--- service log ---'
$log | Write-Host
Write-Host '-------------------'

Assert-That ((Get-Service SolarEdgeUploader).Status -eq 'Running') "the service is still running after $WaitSeconds seconds"
Assert-That (@($log -match 'uploader .* started\. Site 1234567').Count -eq 1) 'it started once and could read its tokens'
Assert-That (@($log -match ' CRITICAL | FATAL ').Count -eq 0) 'nothing fatal was logged'

$status = & $exe status 2>&1 | Out-String
Write-Host $status
Assert-That ($LASTEXITCODE -eq 0 -and $status -match 'site 1234567') "'status' works alongside the service"

# A restart, and running the installer again (as when updating), must both add to today's log, never replace it.
$logFile = Get-ChildItem -LiteralPath (Join-Path $data 'logs') -Filter 'uploader-*.log' | Sort-Object Name | Select-Object -Last 1
$marker = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'),000  INFO [Test] written before the restart"
Add-Content -LiteralPath $logFile.FullName -Value $marker -Encoding UTF8
foreach ($restart in @{ Name = 'a restart'; Run = { Restart-Service SolarEdgeUploader } },
                     @{ Name = 'running the installer again'; Run = { & (Join-Path $app 'install-service.ps1') } }) {
    $before = @(Get-Content -LiteralPath $logFile.FullName -Encoding UTF8)
    & $restart.Run
    Start-Sleep -Seconds 10
    $after = @(Get-Content -LiteralPath $logFile.FullName -Encoding UTF8)
    Write-Host "Log lines before $($restart.Name): $($before.Count); after: $($after.Count)"
    $kept = $after.Count -ge $before.Count -and -not (Compare-Object $before $after[0..($before.Count - 1)] -SyncWindow 0)
    Assert-That $kept "$($restart.Name) kept everything already in the log"
    $all = @(Get-ChildItem -LiteralPath (Join-Path $data 'logs') -Filter 'uploader-*.log' | Get-Content -Encoding UTF8)
    Assert-That (@($all -match 'uploader .* started\. Site 1234567').Count -gt @($before -match 'uploader .* started\. Site 1234567').Count) "$($restart.Name) added a new start to the log"
    $path = (Get-CimInstance Win32_Service -Filter "Name='SolarEdgeUploader'").PathName
    Assert-That ($path -eq "`"$exe`" --config `"$(Join-Path $app 'uploader.json')`"") "the service's command line is right after $($restart.Name)"
}

& (Join-Path $app 'uninstall-service.ps1')
Start-Sleep -Seconds 3
Assert-That (-not (Get-Service SolarEdgeUploader -ErrorAction SilentlyContinue)) 'the service was removed'
