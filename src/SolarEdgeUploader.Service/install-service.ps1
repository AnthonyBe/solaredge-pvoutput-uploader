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

  The program can be in any folder on an NTFS or ReFS drive in this PC, as long as it's a folder of its own. That folder is locked so that
  only Administrators and SYSTEM can change it, because the service runs with full rights: whoever can replace the exe
  gets those rights. Everyone can still open and read it. No other folder is changed.
.EXAMPLE
  .\install-service.ps1
.EXAMPLE
  .\install-service.ps1 -ConfigPath D:\Config\uploader.json
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SolarEdgeUploader',
    [string]$ConfigPath
)
$ErrorActionPreference = 'Stop'

$AdministratorsSid = 'S-1-5-32-544'   # BUILTIN\Administrators (SIDs work on every Windows language)
$SystemSid = 'S-1-5-18'               # NT AUTHORITY\SYSTEM
$UsersSid = 'S-1-5-32-545'            # BUILTIN\Users
$TrustedInstallerSid = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'

function Invoke-Native([string]$What, [scriptblock]$Command) {
    & $Command | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

# Replace the whole DACL with Administrators + SYSTEM (full control), no inheritance, owner Administrators.
# -UsersCanRead lets everyone else open this file or folder, but not change it. It doesn't pass on to what's in a folder,
# so a file or folder made there later (a log, for example) stays private.
function Protect-Path([string]$Path, [bool]$IsDirectory, [switch]$UsersCanRead) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($acl.Access)) { [void]$acl.RemoveAccessRuleAll($rule) }
    $inherit = if ($IsDirectory) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    foreach ($sid in $AdministratorsSid, $SystemSid) {
        $id = New-Object System.Security.Principal.SecurityIdentifier $sid
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $id, 'FullControl', $inherit, 'None', 'Allow'))
    }
    if ($UsersCanRead) {
        $id = New-Object System.Security.Principal.SecurityIdentifier $UsersSid
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $id, 'ReadAndExecute', 'Allow'))
    }
    $acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier $AdministratorsSid))
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# Links anywhere in a folder (without following them).
function Get-Link([string]$Folder) {
    foreach ($item in Get-ChildItem -LiteralPath $Folder -Force) {
        if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { $item.FullName }
        elseif ($item.PSIsContainer) { Get-Link $item.FullName }
    }
}

# Lock a folder and everything in it to Administrators and SYSTEM. Not if there's a link in it, which could lead the
# changes to another file.
function Protect-Tree([string]$Path) {
    $links = @(Get-Link $Path)
    if ($links) { throw "$($links[0]) is a link to somewhere else, so $Path can't be locked safely. Remove the link, then run this script again." }
    Protect-Path $Path $true
    if (Get-ChildItem -LiteralPath $Path -Force) {
        # Existing files and folders: make Administrators the owner (an owner can always change a file's permissions),
        # then drop their own entries so they inherit the folder's. /C carries on past a failing file so the rest are
        # still fixed; the output names any file that failed.
        $children = Join-Path $Path '*'
        $output = icacls $children /setowner "*$AdministratorsSid" /T /C /L /Q 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Taking ownership of files in $Path failed (exit code $LASTEXITCODE):`n$($output -join "`n")" }
        $output = icacls $children /reset /T /C /L /Q 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Resetting permissions inside $Path failed (exit code $LASTEXITCODE):`n$($output -join "`n")" }
    }
}

# True if $Path is $Folder or somewhere inside it.
function Test-SameOrInside([string]$Path, [string]$Folder) {
    $p = [System.IO.Path]::GetFullPath($Path).TrimEnd('\') + '\'
    $f = [System.IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\'
    $p.StartsWith($f, [System.StringComparison]::OrdinalIgnoreCase)
}

# A full path without a backslash at the end, except for a drive (C:\), which means something else without it.
function Get-FullPath([string]$Path) {
    $full = [System.IO.Path]::GetFullPath($Path)
    if ($full -eq [System.IO.Path]::GetPathRoot($full)) { $full } else { $full.TrimEnd('\') }
}

# Whether this is a data folder this program has used.
function Test-DataFolder([string]$Path) {
    (Test-Path -LiteralPath (Join-Path $Path 'tokens.dat') -PathType Leaf) -or (Test-Path -LiteralPath (Join-Path $Path 'credits.json') -PathType Leaf)
}

# Whether this is a data folder left behind when it was moved: it holds this program's data and nothing else.
function Test-OldDataFolder([string]$Path) {
    (Test-DataFolder $Path) -and -not (Get-ChildItem -LiteralPath $Path -Force | Where-Object { $_.Name -notmatch $DataItem -and $_.Name -notmatch $PrivateFile })
}

# Whether this is a log folder used before LogDirectory was changed: it holds this program's logs and nothing else.
function Test-LogFolder([string]$Path) {
    $items = @(Get-ChildItem -LiteralPath $Path -Force)
    $items.Count -gt 0 -and -not ($items | Where-Object { $_.PSIsContainer -or $_.Name -notmatch '^uploader-\d{4}-\d\d-\d\d\.log$' })
}

# The folders between the program folder and something of ours further down, e.g. 'settings' for settings\uploader.json.
function Get-FolderBetween([string]$Folder, [string[]]$Own) {
    foreach ($path in $Own) {
        for ($parent = [System.IO.Directory]::GetParent($path); $parent -and $parent.FullName -ne $Folder -and (Test-SameOrInside $parent.FullName $Folder); $parent = $parent.Parent) {
            $parent.FullName
        }
    }
}

# The program's own files, which everyone may read, including backup copies of the exe.
$PublicFile = '^(SolarEdgeUploader.*|uploader\.sample\.json|(un)?install-service.*\.ps1|(README|LICENSE|CHANGELOG).*|desktop\.ini|thumbs\.db)$'
# Other settings files and logs, which people can have in the program folder too.
$PrivateFile = '^(uploader.*\.json|uploader-\d{4}-\d\d-\d\d\.log)$'
# What the program keeps in its data folder.
$DataItem = '^(tokens\.dat|credits\.json|update-check\.json|(tokens\.dat|credits\.json)\.lock|\..+\.tmp|logs|site-(\d+|unauthorised)|pvoutput-[a-z0-9.-]+-\d+)$'

# What's directly in a folder that isn't part of this program. $Own is the config, data and log folder. Data and
# logs left behind when those folders were moved are fine too. Links never are: a link could lead the permission changes somewhere else.
function Get-UnrelatedItem([string]$Folder, [string[]]$Own) {
    $holdsData = Test-DataFolder $Folder
    Get-ChildItem -LiteralPath $Folder -Force | Where-Object {
        $item = $_
        $isLink = ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
        $isOwn = $Own -contains $item.FullName -or ($holdsData -and $item.Name -match $DataItem)
        if (-not $isOwn) {
            if ($item.PSIsContainer) { $isOwn = (Test-OldDataFolder $item.FullName) -or (Test-LogFolder $item.FullName) }
            else { $isOwn = $item.Name -match $PublicFile -or $item.Name -match $PrivateFile }
        }
        $isLink -or -not $isOwn
    }
}

# Folders above $Folder that other accounts may be able to rename, and so swap for one of their own.
function Get-OpenParent([string]$Folder) {
    $rights = [System.Security.AccessControl.FileSystemRights]
    $deleteChild = [int]$rights::DeleteSubdirectoriesAndFiles
    $takeOver = [int]$rights::ChangePermissions -bor [int]$rights::TakeOwnership -bor 0x10000000   # GENERIC_ALL
    $trusted = $AdministratorsSid, $SystemSid, $TrustedInstallerSid
    $sidType = [System.Security.Principal.SecurityIdentifier]
    for ($parent = [System.IO.Directory]::GetParent($Folder); $parent; $parent = $parent.Parent) {
        if (-not $parent.Exists) { continue }   # this script makes it later
        $acl = Get-Acl -LiteralPath $parent.FullName
        # A drive itself can't be renamed, so there only the right to delete what's in it matters.
        $mask = $deleteChild -bor $takeOver
        if ($parent.Parent) { $mask = $mask -bor [int]$rights::Delete }
        $open = @($acl.GetAccessRules($true, $true, $sidType) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted -and
            -not ($_.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) -and
            ([int]$_.FileSystemRights -band $mask)
        })
        if ($open.Count -or $acl.GetOwner($sidType).Value -notin $trusted) { $parent.FullName }
    }
}

$exe = Join-Path $PSScriptRoot 'SolarEdgeUploader.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "SolarEdgeUploader.exe not found in $PSScriptRoot" }

# Same precedence as the app: -ConfigPath, then SOLAREDGE_UPLOADER_CONFIG, then uploader.json next to the exe.
# A relative -ConfigPath starts at the current folder, as in any script; the variable's at the exe's folder, as in the app.
if ($ConfigPath) { $ConfigPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ConfigPath) }
else { $ConfigPath = [System.IO.Path]::Combine($PSScriptRoot, $(if ($env:SOLAREDGE_UPLOADER_CONFIG) { $env:SOLAREDGE_UPLOADER_CONFIG } else { 'uploader.json' })) }
$ConfigPath = [System.IO.Path]::GetFullPath($ConfigPath)
if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "$ConfigPath not found. Copy uploader.sample.json to uploader.json and edit it." }

# Same precedence as the app: SOLAREDGE_UPLOADER_DataDirectory, then the config's DataDirectory, then the default.
$configText = Get-Content -LiteralPath $ConfigPath -Raw
try { $settings = $configText | ConvertFrom-Json }
catch { throw "$ConfigPath isn't valid JSON. Look for a missing or extra quote, comma or brace. $_" }
$dataDir = $env:SOLAREDGE_UPLOADER_DataDirectory
if (-not $dataDir) { $dataDir = $settings.DataDirectory }
if (-not $dataDir) { $dataDir = 'C:\ProgramData\SolarEdgeUploader' }
$dataDir = Get-FullPath $dataDir
$logDir = $env:SOLAREDGE_UPLOADER_LogDirectory
if (-not $logDir) { $logDir = $settings.LogDirectory }
if (-not $logDir) { $logDir = Join-Path $dataDir 'logs' }
$logDir = Get-FullPath $logDir

# Lock the program folder before running the exe. The config and data folder come later: they may be inside it, and need
# stricter permissions.
if (Test-SameOrInside $PSScriptRoot $dataDir) {
    Write-Host "The program is inside its data folder ($dataDir), so it's locked along with the data."   # 0.1.7 allowed this
} else {
    $drive = [System.IO.Path]::GetPathRoot($PSScriptRoot)
    if ($PSScriptRoot -eq $drive) {
        throw "The program is directly on the drive $drive. Give it a folder of its own, then run this script again from there. Nothing was changed."
    }
    $format = ''
    if ($drive -match '^[A-Za-z]:\\$') {
        $info = New-Object System.IO.DriveInfo $drive
        if ($info.DriveType -ne 'Network') { $format = $info.DriveFormat }
    }
    if ($format -notin 'NTFS', 'ReFS') {
        throw "$PSScriptRoot can't be locked, because it isn't on an NTFS or ReFS drive in this PC. Put the program on one, such as C:, then run this script again from there. Nothing was changed."
    }

    $own = @($ConfigPath, $dataDir, $logDir)
    $between = @(Get-FolderBetween $PSScriptRoot $own | Where-Object { -not (Test-SameOrInside $_ $dataDir) } | Select-Object -Unique)
    $folders = @($PSScriptRoot) + @($between | Where-Object { Test-Path -LiteralPath $_ })
    # A log folder that's in the program folder but not in the data folder. It must hold nothing but logs.
    $logFolder = @($logDir | Where-Object {
        (Test-SameOrInside $_ $PSScriptRoot) -and -not (Test-SameOrInside $_ $dataDir) -and $folders -notcontains $_ -and (Test-Path -LiteralPath $_) })
    $unrelated = @($folders + $logFolder | ForEach-Object { Get-UnrelatedItem $_ ($own + $between) })
    if ($unrelated) {
        throw ("$PSScriptRoot also holds things that aren't part of this program ($(($unrelated | Select-Object -First 3).Name -join ', ')). " +
            'This script locks the program folder, so give the program a folder of its own (or move those things out), then run it again from there. Nothing was changed.')
    }
    # Links deeper down, in the data and log folders.
    $links = @($folders | ForEach-Object { Get-ChildItem -LiteralPath $_ -Force } | Where-Object { $_.PSIsContainer -and $between -notcontains $_.FullName } |
        ForEach-Object { Get-Link $_.FullName })
    if ($links) { throw "$($links[0]) is a link to somewhere else, so its folder can't be locked safely. Remove the link, then run this script again. Nothing was changed." }

    # The program refuses a data folder with other files in it, but it can only run once its own folder is locked. So one
    # in there is checked here first, before its permissions change.
    if ((Test-SameOrInside $dataDir $PSScriptRoot) -and (Test-Path -LiteralPath $dataDir) -and -not (Test-DataFolder $dataDir)) {
        $other = @(Get-ChildItem -LiteralPath $dataDir -Force | Where-Object { $_.Name -notmatch $DataItem -and $_.Name -notmatch '^(desktop\.ini|thumbs\.db)$' -and $own -notcontains $_.FullName })
        if ($other) {
            throw "The data folder $dataDir already holds other files or folders ($(($other | Select-Object -First 3).Name -join ', ')). Set DataDirectory to a folder of its own, then run this script again. Nothing was changed."
        }
    }

    # A new log folder in the program folder is made now, or the service would make one that everyone can read.
    if ((Test-SameOrInside $logDir $PSScriptRoot) -and -not (Test-SameOrInside $logDir $dataDir) -and -not (Test-Path -LiteralPath $logDir)) {
        New-Item -ItemType Directory -Force -Path $logDir | Out-Null
        $folders = @($PSScriptRoot) + @($between | Where-Object { Test-Path -LiteralPath $_ })
        $logFolder = @($logDir)
    }

    # Settings, data and logs may be private, so nobody else gets to read them. They all come first: the folders' own
    # permissions would otherwise reach them, even if this script then stopped.
    $public = @()
    foreach ($folder in $folders) {
        foreach ($item in Get-ChildItem -LiteralPath $folder -Force | Where-Object { $between -notcontains $_.FullName }) {
            if (-not $item.PSIsContainer -and $item.FullName -ne $ConfigPath -and $item.Name -match $PublicFile) { $public += $item.FullName }
            elseif ($item.PSIsContainer) { Protect-Tree $item.FullName }
            else { Protect-Path $item.FullName $false }
        }
    }
    foreach ($folder in $logFolder) { Protect-Tree $folder }
    foreach ($folder in $folders) { Protect-Path $folder $true -UsersCanRead }
    # The files too: one unzipped without administrator rights belongs to that account, which could then change it back.
    foreach ($file in $public) { Protect-Path $file $false -UsersCanRead }
    Write-Host "Locked $PSScriptRoot so that only Administrators and SYSTEM can change it."
}

# A warning, not a refusal: people can keep the program, its config and its data where they like.
$openParents = @($PSScriptRoot, $ConfigPath, $dataDir | ForEach-Object { Get-OpenParent $_ } | Select-Object -Unique)
if ($openParents) {
    Write-Warning ("Other accounts on this PC may be able to rename or replace things in $($openParents -join ' and '), and so put another program, " +
        'config or data folder in place of this one while the service is stopped. That only matters if you share this PC or are worried about malware. To avoid it, ' +
        'keep them in folders that only administrators can change, such as C:\Program Files. The installation continues.')
}

# The config holds the SolarEdge client secret and the PVOutput API key. It's kept open so that nothing can write to it or
# replace it (not even a program that opened it earlier) while it's locked and checked, and the data folder it names is too.
try { $configHeld = [System.IO.File]::Open($ConfigPath, 'Open', 'Read', 'Read') }
catch { throw "$ConfigPath is in use by another program. Close that program, then run this script again. $_" }
try {
    Protect-Path $ConfigPath $false
    if ((Get-Content -LiteralPath $ConfigPath -Raw) -cne $configText) { throw "$ConfigPath was changed while this script was running. Run it again." }
    & $exe validate --config $ConfigPath
    if ($LASTEXITCODE -ne 0) { throw 'Fix the configuration errors above, then run this script again.' }
    # The data folder holds the tokens (machine-scope DPAPI, so the ACL is what keeps other local accounts out).
    New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
    Protect-Tree $dataDir
}
finally { $configHeld.Dispose() }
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
    Where-Object { $_ -and $_ -notlike 'SOLAREDGE_UPLOADER_DataDirectory=*' -and $_ -notlike 'SOLAREDGE_UPLOADER_LogDirectory=*' })
$serviceEnv += "SOLAREDGE_UPLOADER_DataDirectory=$([System.IO.Path]::GetFullPath($dataDir))"
if ($env:SOLAREDGE_UPLOADER_LogDirectory) {
    $serviceEnv += "SOLAREDGE_UPLOADER_LogDirectory=$logDir"
    Write-Host "The service will log to $logDir, from SOLAREDGE_UPLOADER_LogDirectory, whatever the config says. To change that, clear the variable and run this script again."
}
Set-ItemProperty -LiteralPath $serviceKey -Name Environment -Type MultiString -Value ([string[]]$serviceEnv)
# Restart automatically after a crash: 1 min, 1 min, 5 min; reset the count after a day. The failure flag makes a stop
# with a non-zero exit code (the app's fatal-error path) count as a failure too, not just a crash.
Invoke-Native 'Setting restart-on-failure' { sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 }
Invoke-Native 'Setting the failure-actions flag' { sc.exe failureflag $ServiceName 1 }

Start-Service -Name $ServiceName
Get-Service -Name $ServiceName | Format-Table Name, Status, StartType
