<#
.SYNOPSIS
  Installs the packaged zip outside Program Files, and checks that only the program's own folders are locked.
.DESCRIPTION
  Runs in CI in Windows PowerShell 5.1. Any signed-in account can change a new folder at the top of a drive, so this is
  what installing to a folder such as D:\Application\SolarEdgeUploader is like. Uses made-up credentials and
  unreachable .invalid addresses, so nothing is sent to SolarEdge or PVOutput.
#>
param([Parameter(Mandatory)][string]$ZipPath)
$ErrorActionPreference = 'Stop'

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
    Write-Host "OK: $Message"
}

$apps = 'C:\Application'
$app = Join-Path $apps 'SolarEdgeUploader'
$data = Join-Path $app 'data'
$config = Join-Path $app 'uploader.json'
$exe = Join-Path $app 'SolarEdgeUploader.exe'
$otherApp = Join-Path $apps 'Other app'
$write = [int][System.Security.AccessControl.FileSystemRights]'WriteData, AppendData, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
$read = [int][System.Security.AccessControl.FileSystemRights]::ReadData

# Whether an account other than Administrators and SYSTEM has any of these rights (or owns it, so could take them).
function Test-Open([string]$Path, [int]$Rights) {
    $sid = [System.Security.Principal.SecurityIdentifier]
    $admins = 'S-1-5-32-544', 'S-1-5-18'
    $acl = Get-Acl -LiteralPath $Path
    $acl.GetOwner($sid).Value -notin $admins -or @($acl.GetAccessRules($true, $true, $sid) | Where-Object {
        $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $admins -and ([int]$_.FileSystemRights -band $Rights) }).Count -gt 0
}
function Get-Sddl([string]$Path) { (Get-Acl -LiteralPath $Path).Sddl }

function Write-Config([string]$DataDirectory) {
    $c = Get-Content -LiteralPath (Join-Path $app 'uploader.sample.json') -Raw | ConvertFrom-Json
    $c.SolarEdge.ClientId = 'ci-client'
    $c.SolarEdge.ClientSecret = 'ci-secret'
    $c.SolarEdge | Add-Member -NotePropertyName ApiBaseUrl -NotePropertyValue 'https://solaredge.invalid/v2'
    $c.PvOutput.ApiKey = 'ci-key'
    $c.PvOutput.DryRun = $true
    $c.PvOutput | Add-Member -NotePropertyName ServiceUrl -NotePropertyValue 'https://pvoutput.invalid'
    $c.DataDirectory = $DataDirectory
    [System.IO.File]::WriteAllText($config, ($c | ConvertTo-Json -Depth 5))   # UTF-8 without a BOM
}

# Runs the installer, and returns the error it stopped with ('' if it finished).
function Invoke-Installer([string]$Folder) {
    try { & (Join-Path $Folder 'install-service.ps1') -WarningVariable script:warned | Out-Host; '' }
    catch { "$_" }
}

# Runs a command of the program. Its errors are expected, and Windows PowerShell would stop at them.
function Invoke-Uploader([string]$Command) {
    $ErrorActionPreference = 'Continue'
    $text = & $exe $Command 2>&1 | Out-String
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Text = $text }
}

New-Item -ItemType Directory -Force -Path $otherApp | Out-Null
Set-Content -LiteralPath (Join-Path $otherApp 'settings.txt') -Value 'not ours'
Expand-Archive -LiteralPath $ZipPath -DestinationPath $app -Force
Assert-That (Test-Open $exe $write) 'before installing, other accounts can replace the exe (so this test means something)'
$appsBefore = Get-Sddl $apps
$otherBefore = Get-Sddl $otherApp

# --- Data folders that must be refused, before anything is locked
foreach ($bad in 'C:\', 'C:\ProgramData', 'C:\Users', $env:SystemRoot, $otherApp, $apps) {
    $before = Get-Sddl $bad
    Write-Config $bad
    foreach ($command in 'validate', 'status') {
        $result = Invoke-Uploader $command
        Assert-That ($result.ExitCode -eq 2 -and $result.Text -match 'DataDirectory') "'$command' refuses the data folder $bad"
    }
    Assert-That ((Get-Sddl $bad) -eq $before) "the permissions of $bad are unchanged"
}

# --- The program among other things: refused, with nothing changed
Write-Config $data
$stray = Join-Path $app 'Another program'
New-Item -ItemType Directory -Path $stray | Out-Null
$before = Get-Sddl $app
$problem = Invoke-Installer $app
Assert-That ($problem -match 'Another program') "the installer stops when the folder isn't the program's own: $problem"
Assert-That ((Get-Sddl $app) -eq $before) 'and changes nothing'
Remove-Item -LiteralPath $stray

# --- A folder of its own, with a file that a standard account owns and has its own rights to
$backup = Join-Path $app 'SolarEdgeUploader - Copy.exe'
Copy-Item -LiteralPath $exe -Destination $backup
$output = icacls $backup /grant '*S-1-5-32-545:F'
if ($LASTEXITCODE -ne 0) { throw "icacls failed: $output" }
Copy-Item -LiteralPath $config -Destination (Join-Path $app 'uploader.old.json')

Add-Type -AssemblyName System.Security
$now = [DateTimeOffset]::UtcNow
$tokens = @{
    SiteId = 1234567; AccessToken = 'ci-access'; AccessTokenExpiresUtc = $now.AddHours(2).ToString('o')
    RefreshToken = 'ci-refresh'; RefreshTokenIssuedUtc = $now.ToString('o')
} | ConvertTo-Json
$utf8 = [System.Text.Encoding]::UTF8
New-Item -ItemType Directory -Force -Path $data | Out-Null
[System.IO.File]::WriteAllBytes((Join-Path $data 'tokens.dat'), [System.Security.Cryptography.ProtectedData]::Protect(
    $utf8.GetBytes($tokens), $utf8.GetBytes('SolarEdgeUploader/tokens/v1'), 'LocalMachine'))

foreach ($run in 'installing', 'installing again') {
    $problem = Invoke-Installer $app
    Assert-That ($problem -eq '') "$run works outside Program Files $problem"
    Start-Sleep -Seconds 10
    Assert-That ((Get-Service SolarEdgeUploader).Status -eq 'Running') "the service is running after $run"
    Assert-That ("$script:warned" -match [regex]::Escape($apps)) "$run warns that other accounts could rename $apps"
    foreach ($path in @($app) + @(Get-ChildItem -LiteralPath $app -Force).FullName) {
        Assert-That (-not (Test-Open $path $write)) "only administrators can change $path"
    }
    foreach ($path in $exe, (Join-Path $app 'README.md')) { Assert-That (Test-Open $path $read) "everyone can still read $path" }
    foreach ($path in $config, (Join-Path $app 'uploader.old.json'), $data, (Join-Path $data 'tokens.dat')) {
        Assert-That (-not (Test-Open $path $read)) "only administrators can read $path"
    }
    Assert-That ((Get-Sddl $apps) -eq $appsBefore) "$apps is unchanged"
    Assert-That ((Get-Sddl $otherApp) -eq $otherBefore) "$otherApp is unchanged"
}

& (Join-Path $app 'uninstall-service.ps1')
