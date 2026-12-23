#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs SolarEdgeUploader.exe as an auto-start (delayed) Windows service.
.DESCRIPTION
  Run 'SolarEdgeUploader.exe authorize' and 'SolarEdgeUploader.exe test' first.
  Works in Windows PowerShell 5.1 and PowerShell 7.

  The config file and the data folder (tokens, credit ledger, fetched data) are locked down to Administrators and
  SYSTEM only: any other access entries are removed and inheritance is turned off. The paths used are the ones the
  app itself will use, including SOLAREDGE_UPLOADER_CONFIG and SOLAREDGE_UPLOADER_DataDirectory overrides, and the
  service is always installed with that config (--config) and that data folder (service environment).
.EXAMPLE
  .\install-service.ps1
.EXAMPLE
  .\install-service.ps1 -ConfigPath D:\Config\uploader.json
#>
param(
    [string]$ServiceName = 'SolarEdgeUploader',
    [string]$ConfigPath
)
$ErrorActionPreference = 'Stop'

$AdministratorsSid = 'S-1-5-32-544'   # BUILTIN\Administrators (SIDs work on every Windows language)
$SystemSid = 'S-1-5-18'               # NT AUTHORITY\SYSTEM

function Invoke-Native([string]$What, [scriptblock]$Command) {
    & $Command | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

# Replace the whole DACL with Administrators + SYSTEM (full control), no inheritance, owner Administrators.
function Protect-Path([string]$Path, [bool]$IsDirectory) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($acl.Access)) { [void]$acl.RemoveAccessRuleAll($rule) }
    $inherit = if ($IsDirectory) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    foreach ($sid in $AdministratorsSid, $SystemSid) {
        $id = New-Object System.Security.Principal.SecurityIdentifier $sid
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $id, 'FullControl', $inherit, 'None', 'Allow'))
    }
    $acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier $AdministratorsSid))
    Set-Acl -LiteralPath $Path -AclObject $acl
}

$exe = Join-Path $PSScriptRoot 'SolarEdgeUploader.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "SolarEdgeUploader.exe not found in $PSScriptRoot" }

# Same precedence as the app: -ConfigPath, then SOLAREDGE_UPLOADER_CONFIG, then uploader.json next to the exe.
if (-not $ConfigPath) { $ConfigPath = $env:SOLAREDGE_UPLOADER_CONFIG }
if (-not $ConfigPath) { $ConfigPath = Join-Path $PSScriptRoot 'uploader.json' }
$ConfigPath = [System.IO.Path]::GetFullPath($ConfigPath)
if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "$ConfigPath not found. Copy uploader.sample.json to uploader.json and edit it." }

& $exe validate --config $ConfigPath
if ($LASTEXITCODE -ne 0) { throw 'Fix the configuration errors above, then run this script again.' }

# Same precedence as the app: SOLAREDGE_UPLOADER_DataDirectory, then the config's DataDirectory, then the default.
$dataDir = $env:SOLAREDGE_UPLOADER_DataDirectory
if (-not $dataDir) { $dataDir = (Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json).DataDirectory }
if (-not $dataDir) { $dataDir = 'C:\ProgramData\SolarEdgeUploader' }
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null

# The config holds the SolarEdge client secret and the PVOutput API key; the data folder holds the tokens
# (machine-scope DPAPI, so the ACL is what keeps other local accounts out).
Protect-Path $ConfigPath $false
Protect-Path $dataDir $true
if (Get-ChildItem -LiteralPath $dataDir -Force) {
    # Existing files and folders: make Administrators the owner (an owner can always change a file's permissions),
    # then drop their own entries so they inherit the folder's. /C carries on past a failing file so the rest are
    # still fixed; the output names any file that failed.
    $children = Join-Path $dataDir '*'
    $output = icacls $children /setowner "*$AdministratorsSid" /T /C /Q 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Taking ownership of files in the data folder failed (exit code $LASTEXITCODE):`n$($output -join "`n")" }
    $output = icacls $children /reset /T /C /Q 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Resetting permissions inside the data folder failed (exit code $LASTEXITCODE):`n$($output -join "`n")" }
}
Write-Host "Restricted $ConfigPath and $dataDir to Administrators and SYSTEM."

if (-not (Test-Path -LiteralPath (Join-Path $dataDir 'tokens.dat'))) {
    throw "No SolarEdge authorisation yet. Run '.\SolarEdgeUploader.exe authorize' first, then run this script again."
}

# Always pass the config explicitly, so the service uses exactly the file validated and locked down above.
$binPath = "`"$exe`" --config `"$ConfigPath`""
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host "Service $ServiceName already exists; updating it."
    Stop-Service -Name $ServiceName
    # Not sc.exe: Windows PowerShell 5.1 drops the quotes inside $binPath when passing it to a program.
    $result = Get-CimInstance -ClassName Win32_Service | Where-Object { $_.Name -eq $ServiceName } |
        Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $binPath }
    if ($result.ReturnValue -ne 0) { throw "Updating the service failed (error $($result.ReturnValue))." }
} else {
    # Windows PowerShell 5.1's New-Service has no AutomaticDelayedStart, so delayed start is set with sc.exe below.
    New-Service -Name $ServiceName -BinaryPathName $binPath -DisplayName 'SolarEdge PVOutput Uploader' `
        -Description 'Uploads SolarEdge (Monitoring API v2) generation data to pvoutput.org' -StartupType Automatic | Out-Null
}
Invoke-Native 'Setting delayed automatic start' { sc.exe config $ServiceName start= delayed-auto }

# Pin the data folder for the service to exactly the one validated, locked down and checked for tokens above. The
# service doesn't inherit this shell's environment, and a machine-wide variable could otherwise point it elsewhere.
$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
$serviceEnv = @((Get-ItemProperty -LiteralPath $serviceKey -Name Environment -ErrorAction SilentlyContinue).Environment |
    Where-Object { $_ -and $_ -notlike 'SOLAREDGE_UPLOADER_DataDirectory=*' })
$serviceEnv += "SOLAREDGE_UPLOADER_DataDirectory=$([System.IO.Path]::GetFullPath($dataDir))"
Set-ItemProperty -LiteralPath $serviceKey -Name Environment -Type MultiString -Value ([string[]]$serviceEnv)
# Restart automatically after a crash: 1 min, 1 min, 5 min; reset the count after a day. The failure flag makes a stop
# with a non-zero exit code (the app's fatal-error path) count as a failure too, not just a crash.
Invoke-Native 'Setting restart-on-failure' { sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 }
Invoke-Native 'Setting the failure-actions flag' { sc.exe failureflag $ServiceName 1 }

Start-Service -Name $ServiceName
Get-Service -Name $ServiceName | Format-Table Name, Status, StartType
