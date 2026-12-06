<#
.SYNOPSIS
Installs or upgrades the TellTail agent as a Windows service. Run from the extracted package in an elevated PowerShell:
    .\install.ps1 [-ServerUrl <url>] [-ApiKey <key>] [-GrantRead <folder>, ...] [-InstallDir <path>] [-DataDir <path>]
The service runs as the virtual account "NT SERVICE\TellTailAgent", in the Event Log Readers group. Settings are in
agent.json in the data folder (kept on upgrade; -ServerUrl and -ApiKey fill in a new one), next to the buffer and
checkpoints. The data folder is owned by Administrators and only SYSTEM, Administrators and the service can use it. It is
locked down before anything else is changed (a new one is created that way); an existing one a non-administrator made or
could replace, or holding files a non-administrator could have put there (or links), is refused; so are data and install
folders below a folder a non-administrator could rename, delete or change the access of (missing ones are created so only
administrators can change them). -GrantRead gives the service read access to log folders it can't read yet.
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TellTail Agent'),
    [string]$DataDir = (Join-Path $env:ProgramData 'TellTail Agent'),
    [string]$ServerUrl,
    [string]$ApiKey,
    [string[]]$GrantRead = @()
)

$ErrorActionPreference = 'Stop'
$name = 'TellTailAgent'
$account = "NT SERVICE\$name"
$exeName = 'TellTail.Agent.exe'
$source = Join-Path $PSScriptRoot 'app'
$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
$system = 'S-1-5-18'
$administrators = 'S-1-5-32-544'
$trustedInstaller = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'

function Invoke-Native([string]$File, [string[]]$Arguments) {
    $output = & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File $Arguments failed ($LASTEXITCODE): $output" }
}

# Absolute and normalized (no ..): relative to the current folder, as typed here.
function Resolve-FullPath([string]$Path) { [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)) }

# The SID of a service's virtual account (NT SERVICE\<name>), as sc.exe showsid computes it.
function Get-ServiceSid([string]$ServiceName) {
    $sha1 = [System.Security.Cryptography.SHA1]::Create()
    try { $hash = $sha1.ComputeHash([System.Text.Encoding]::Unicode.GetBytes($ServiceName.ToUpperInvariant())) } finally { $sha1.Dispose() }
    'S-1-5-80-' + ((0..4 | ForEach-Object { [BitConverter]::ToUInt32($hash, $_ * 4) }) -join '-')
}

function Test-Link($Item) { [bool]($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) }

function Assert-NotLink([string]$Path, [string]$Message) {
    if (Test-Link (Get-Item -LiteralPath $Path -Force)) { throw $Message }
}

# Access rights (any of them) that let an account replace a folder or change who may use it: delete, change permissions,
# take ownership, generic all; in a parent folder, delete what it holds.
$replaceRights = 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000
$deleteChildRights = 0x40 -bor 0x40000 -bor 0x80000 -bor 0x10000000
# Any change at all (write data, append, attributes, delete child, delete, permissions, owner, generic write or all).
$writeRights = 0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor $replaceRights -bor 0x40000000

# Allow entries of a file or folder that give an account outside $trusted any of $Rights to the item itself.
function Get-UntrustedAccess([string]$Path, [int]$Rights) {
    @((Get-Acl -LiteralPath $Path).GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) | Where-Object {
        $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted -and ([int]$_.FileSystemRights -band $Rights) -and
            -not ($_.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly)
    })
}

# Owner SID of a file or folder; null when it can't be read.
function Get-OwnerSid([string]$Path) {
    try { (Get-Acl -LiteralPath $Path).GetOwner([System.Security.Principal.SecurityIdentifier]).Value } catch { $null }
}

# An account's name for messages (its SID when it has none, e.g. a deleted account).
function Format-Sid([string]$Sid) {
    if (-not $Sid) { return 'an unknown account' }
    try { (New-Object System.Security.Principal.SecurityIdentifier $Sid).Translate([System.Security.Principal.NTAccount]).Value } catch { $Sid }
}

# The folders above a path: its parent up to the volume root, nearest first.
function Get-Ancestors([string]$Path) {
    $folder = [System.IO.Path]::GetDirectoryName($Path)
    while ($folder) {
        $folder
        $folder = [System.IO.Path]::GetDirectoryName($folder)
    }
}

# Writes a folder's access rules (only those: not its owner), on the folder the path names.
function Set-FolderAccess([string]$Path, [System.Security.AccessControl.DirectorySecurity]$Security) {
    $folder = New-Object System.IO.DirectoryInfo $Path
    if ($folder.GetType().GetMethod('SetAccessControl')) {
        $folder.SetAccessControl($Security) # Windows PowerShell
    } else {
        [System.IO.FileSystemAclExtensions]::SetAccessControl($folder, $Security) # PowerShell 7
    }
}

# Everything in a folder, not following links (junctions, symbolic links) into their targets.
function Get-Tree([string]$Path) {
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force) {
        $item
        if ($item.PSIsContainer -and -not (Test-Link $item)) { Get-Tree $item.FullName }
    }
}

# Whether the data folder has the access Lock-DataFolder gives it (then only trusted accounts can have written in it).
function Test-Locked([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    if (-not $acl.AreAccessRulesProtected -or $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -ne $administrators) { return $false }
    -not @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) |
        Where-Object { $_.IdentityReference.Value -notin $system, $administrators, $serviceSid })
}

# Owned by Administrators; SYSTEM and Administrators full control; nothing inherited, nobody else but the service (granted
# modify once its account exists, see Grant-ServiceAccess: icacls can't name an account that doesn't exist yet).
# Changes the folder itself, never a link's target (/L): if it was swapped for a link meanwhile, the link is refused after.
function Lock-DataFolder([string]$Path) {
    $linked = "The data folder ($Path) is a link (junction or symbolic link); choose a real folder with -DataDir"
    Assert-NotLink $Path $linked
    Invoke-Native icacls.exe @($Path, '/setowner', "*$administrators", '/L', '/Q')
    Invoke-Native icacls.exe @($Path, '/inheritance:r', '/grant:r', "*${system}:(OI)(CI)F", "*${administrators}:(OI)(CI)F", '/L', '/Q')
    # Locked: from here on only trusted accounts can replace it, so this check holds, and the path can be followed.
    Assert-NotLink $Path "$linked. It was replaced by one while installing: check who can change $(Split-Path $Path)"
    # Then the other accounts' entries go: by SID, which (unlike icacls /remove) works for deleted accounts too.
    $acl = Get-Acl -LiteralPath $Path
    $others = @($acl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]) |
        ForEach-Object { $_.IdentityReference.Value } | Where-Object { $_ -notin $system, $administrators, $serviceSid } | Sort-Object -Unique)
    if ($others) {
        foreach ($sid in $others) { $acl.PurgeAccessRules((New-Object System.Security.Principal.SecurityIdentifier $sid)) }
        Set-FolderAccess $Path $acl
    }
    if (-not (Test-Locked $Path)) { throw "Locking the data folder ($Path) failed: check its access (icacls `"$Path`")" }
}

# The service's modify access to the (locked) data folder, once the service and its account exist.
function Grant-ServiceAccess([string]$Path) {
    Assert-NotLink $Path "The data folder ($Path) is a link (junction or symbolic link); choose a real folder with -DataDir"
    Invoke-Native icacls.exe @($Path, '/grant:r', "${account}:(OI)(CI)M", '/L', '/Q')
}

# Creates the data folder with that access from the start (and its owner), so nobody else can change it in between; or,
# with -ServiceRights ReadAndExecute, a folder above it (or above the install folder) that only administrators can change.
function New-LockedFolder([string]$Path, [string]$ServiceRights = 'Modify') {
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetOwner((New-Object System.Security.Principal.SecurityIdentifier $administrators))
    $security.SetAccessRuleProtection($true, $false)
    foreach ($grant in @(@($system, 'FullControl'), @($administrators, 'FullControl'), @($serviceSid, $ServiceRights))) {
        $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
            (New-Object System.Security.Principal.SecurityIdentifier $grant[0]), [System.Security.AccessControl.FileSystemRights]$grant[1],
            'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    }
    if ([System.IO.Directory].GetMethod('CreateDirectory', [type[]]@([string], [System.Security.AccessControl.DirectorySecurity]))) {
        [System.IO.Directory]::CreateDirectory($Path, $security) | Out-Null # Windows PowerShell
    } else {
        [System.IO.FileSystemAclExtensions]::Create((New-Object System.IO.DirectoryInfo $Path), $security) # PowerShell 7
    }
    # Creating one that exists (made by someone else just now) keeps it as it is.
    if ((Test-Link (Get-Item -LiteralPath $Path -Force)) -or -not (Test-Locked $Path)) {
        throw "$Path was created by another account while installing; check it, delete it, and run this again"
    }
}

# A folder can be swapped (with what it holds) by whoever can rename or delete any folder above it, or change who may:
# so each one must be owned by a trusted account, and give no other account the right to delete it, change its access or
# owner, or delete what it holds. Checked from the volume root down; missing ones are created locked as they are reached
# (their parent, checked just before, keeps them so). Links are refused: their own access says nothing about the target's.
function Assert-SafeAncestors([string]$Path, [string]$Option) {
    $ancestors = @(Get-Ancestors $Path)
    [array]::Reverse($ancestors)
    foreach ($folder in $ancestors) {
        if (-not (Test-Path -LiteralPath $folder)) {
            New-LockedFolder $folder 'ReadAndExecute'
            continue
        }
        if (Test-Link (Get-Item -LiteralPath $folder -Force)) {
            throw "$folder (above $Path) is a link (junction or symbolic link); choose a path without links with $Option"
        }
        $owner = Get-OwnerSid $folder
        $access = @(Get-UntrustedAccess $folder ($replaceRights -bor $deleteChildRights))
        if ($owner -notin $trusted -or $access) {
            throw ("$folder (above $Path) is owned by $(Format-Sid $owner), or lets other accounts delete, rename or change " +
                "the access of it or what it holds ($(($access | ForEach-Object { Format-Sid $_.IdentityReference.Value } | Sort-Object -Unique) -join ', ')), " +
                "so they could replace $Path with their own; choose another $Option, or make it changeable only by administrators")
        }
    }
}

if (-not (Test-Path (Join-Path $source $exeName))) { throw "$exeName not found in $source" }

# Upgrade: keep the installed folders unless overridden here (the data folder is in the service's command line).
$service = Get-CimInstance Win32_Service -Filter "Name='$name'"
if ($service) {
    if (-not $PSBoundParameters.ContainsKey('InstallDir') -and $service.PathName -match '^"([^"]+)"') { $InstallDir = Split-Path $Matches[1] }
    if (-not $PSBoundParameters.ContainsKey('DataDir') -and $service.PathName -match '--config "([^"]+)"') { $DataDir = Split-Path $Matches[1] }
}

# The install folder is replaced wholesale, so it must hold only the agent.
$InstallDir = Resolve-FullPath $InstallDir
$DataDir = Resolve-FullPath $DataDir
$exe = Join-Path $InstallDir $exeName
$config = Join-Path $DataDir 'agent.json'
$serviceSid = Get-ServiceSid $name
if ((Test-Path $InstallDir) -and -not (Test-Path $exe) -and (Get-ChildItem -Path $InstallDir -Force | Select-Object -First 1)) {
    throw "$InstallDir is not empty and is not a TellTail agent install; choose another -InstallDir"
}
if (($DataDir.TrimEnd('\') + '\').StartsWith($InstallDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "The data folder ($DataDir) must be outside the install folder ($InstallDir), which upgrades replace"
}

# Accounts a non-administrator can't act as, nor make the owner of what they create: what they own, a non-administrator
# didn't make (and can't replace, unless its access lets them: checked too).
$trusted = @($system, $administrators, $trustedInstaller, $serviceSid, [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
try { $trusted += @(Get-LocalGroupMember -SID $administrators | ForEach-Object { $_.SID.Value }) } catch { }

# The data folder, locked down before anything else changes. ProgramData lets any user create folders, and change empty
# folders an administrator made there into links (they can add to them), so one that was there before may have been made
# (and filled) by someone else, or be replaced by a link while this runs; the steps below would then change the link's
# target. So: a new one is created locked; an existing one is used only if an earlier install locked it, or a trusted
# account owns it and no one else may replace it, and it is locked at once (refusing it if it became a link meanwhile).
# The folders above it must not let anyone else replace it either (agent.json is read through them). Its contents are
# checked once the service has stopped.
Assert-SafeAncestors $DataDir '-DataDir'
$wasLocked = $false
if (Test-Path -LiteralPath $DataDir) {
    Assert-NotLink $DataDir "The data folder ($DataDir) is a link (junction or symbolic link); choose a real folder with -DataDir"
    $wasLocked = Test-Locked $DataDir
    if (-not $wasLocked) {
        $owner = Get-OwnerSid $DataDir
        $access = @(Get-UntrustedAccess $DataDir $replaceRights)
        if ($owner -notin $trusted -or $access) {
            throw ("The data folder ($DataDir) exists and was made by $(Format-Sid $owner), or lets other accounts replace it " +
                "($(($access | ForEach-Object { Format-Sid $_.IdentityReference.Value } | Sort-Object -Unique) -join ', ')): a non-administrator may have made it or " +
                "may replace it with a link. Check what it holds, delete it (or choose another -DataDir), and run this again")
        }
    }
} else {
    New-LockedFolder $DataDir
}
Lock-DataFolder $DataDir
# The service's program, likewise: nobody else may swap the install folder.
Assert-SafeAncestors $InstallDir '-InstallDir'

# Stop first so files are not replaced under a running process.
if ($service) {
    Stop-Service -Name $name -Force
    # Stop-Service can return before the process has exited (e.g. stopped while starting): wait, or files stay locked.
    $ids = @(Get-CimInstance Win32_Process -Filter "Name='$exeName'" |
        Where-Object { $_.ProcessId -eq $service.ProcessId -or $_.ExecutablePath -eq $exe } | ForEach-Object ProcessId)
    if ($ids) {
        # Polled by listing processes: Wait-Process needs a handle to the process and, without one (Access is denied), returns at once with an error SilentlyContinue would hide.
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        while ((Get-Process -Id $ids -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
        if (Get-Process -Id $ids -ErrorAction SilentlyContinue) { throw "$exeName ($ids) did not exit within 60 s of stopping the service" }
    }
}

if (Test-Path -LiteralPath $InstallDir) {
    # Never delete through a link (into its target): the folder itself, or anything in it.
    if ((Test-Link (Get-Item -LiteralPath $InstallDir -Force)) -or @(Get-Tree $InstallDir | Where-Object { Test-Link $_ })) {
        throw "$InstallDir is, or holds, a link (junction or symbolic link); check it, delete it (or choose another -InstallDir), and run this again"
    }
    Remove-Item -LiteralPath $InstallDir -Recurse -Force
}
# Created locked, so nobody else can have made it (or add to it) between the delete and the copy.
New-LockedFolder $InstallDir 'ReadAndExecute'
Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force

# The service first: its account must exist before it can be given access.
$binaryPath = "`"$exe`" --config `"$config`""
if ($service) {
    $result = $service | Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $binaryPath }
    if ($result.ReturnValue -ne 0) { throw "Updating the service path failed ($($result.ReturnValue))" }
} else {
    New-Service -Name $name -BinaryPathName $binaryPath -DisplayName 'TellTail Agent' -Description 'TellTail log shipping agent' -StartupType Automatic | Out-Null
}
# Least privilege: a per-service virtual account that can change only the data folder.
Invoke-Native sc.exe @('config', $name, 'obj=', $account)
Grant-ServiceAccess $DataDir

# The data folder's contents (it is locked: nobody else can add to it now). Refused if it holds links, or anything other
# accounts may change, or (unless an earlier install locked it) anything an untrusted account owns.
$suspect = @(Get-Tree $DataDir | Where-Object {
    (Test-Link $_) -or (-not $wasLocked -and (Get-OwnerSid $_.FullName) -notin $trusted) -or (Get-UntrustedAccess $_.FullName $writeRights)
})
if ($suspect) {
    throw ("$DataDir holds links, or files not owned by an administrator or that others may change, so it may not be safe to use: " +
        (($suspect | Select-Object -First 5 | ForEach-Object FullName) -join ', ') +
        ". Check them; then delete them, or take ownership (icacls <path> /setowner *S-1-5-32-544 /L) and reset their access to trust them, and run this again")
}
# Then all of it owned by Administrators, with only the access it inherits: one folder at a time, on the items themselves
# (/L), never recursively (icacls /T follows links into their targets, even with /L).
foreach ($folder in @($DataDir) + @(Get-Tree $DataDir | Where-Object { $_.PSIsContainer } | ForEach-Object FullName)) {
    Invoke-Native icacls.exe @((Join-Path $folder '*'), '/setowner', "*$administrators", '/L', '/Q')
    Invoke-Native icacls.exe @((Join-Path $folder '*'), '/reset', '/L', '/Q')
}

if (-not (Test-Path -LiteralPath $config)) {
    # The template as is, with the values filled in as JSON strings, and the data folder set.
    $text = Get-Content -Raw -Path (Join-Path $PSScriptRoot 'agent.json')
    $text = $text.Replace('"Agent": {', '"Agent": {' + "`n" + '    "DataPath": ' + ((Join-Path $DataDir 'data') | ConvertTo-Json) + ',')
    if ($ServerUrl) { $text = $text.Replace('"Url": ""', '"Url": ' + ($ServerUrl | ConvertTo-Json)) }
    if ($ApiKey) { $text = $text.Replace('"ApiKey": ""', '"ApiKey": ' + ($ApiKey | ConvertTo-Json)) }
    [System.IO.File]::WriteAllText($config, $text)
} elseif ($ServerUrl -or $ApiKey) {
    Write-Warning "$config exists and was kept; -ServerUrl and -ApiKey only fill in a new one"
}
# It holds the API key: the service reads it, administrators manage it, nobody else sees it.
Invoke-Native icacls.exe @($config, '/setowner', "*$administrators", '/L', '/Q')
Invoke-Native icacls.exe @($config, '/inheritance:r', '/grant:r', "*${system}:F", "*${administrators}:F", "${account}:R", '/L', '/Q')
Invoke-Native icacls.exe @($InstallDir, '/grant', "${account}:(OI)(CI)RX", '/Q')
foreach ($folder in $GrantRead) {
    Invoke-Native icacls.exe @((Resolve-FullPath $folder), '/grant', "${account}:(OI)(CI)RX", '/Q')
}
# Event Log Readers (S-1-5-32-573): the System and other channels; Application is readable by services anyway.
try {
    Add-LocalGroupMember -SID 'S-1-5-32-573' -Member $account
} catch [Microsoft.PowerShell.Commands.MemberExistsException] {
}
# Restart after crashes: 5 s, 5 s, then 60 s; reset the count after a day.
Invoke-Native sc.exe @('failure', $name, 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/60000')

# Event Log source for the agent's own warnings and errors (creating it needs admin, so do it here).
if (-not [System.Diagnostics.EventLog]::SourceExists('TellTail.Agent')) {
    [System.Diagnostics.EventLog]::CreateEventSource('TellTail.Agent', 'Application')
}

# Settings can also be service environment variables (Agent__Server__ApiKey=...), which override agent.json. The data
# folder is agent.json's DataPath (so --check finds it too); a kept agent.json without one gets it from the environment.
$settings = Get-Content -Raw -Path $config | ConvertFrom-Json
$environment = @(@((Get-ItemProperty -Path $serviceKey -Name Environment -ErrorAction SilentlyContinue).Environment) |
    Where-Object { $_ -and -not ($_ -like 'Agent__DataPath=*') })
if (-not $settings.Agent.DataPath) {
    $dataPath = Join-Path $DataDir 'data'
    $environment += "Agent__DataPath=$dataPath"
    Write-Warning "$config has no Agent.DataPath; add `"DataPath`": $($dataPath | ConvertTo-Json) to its Agent section (until then the service gets it from its environment, and --check needs --Agent:DataPath=`"$dataPath`")"
}
if ($environment) {
    Set-ItemProperty -Path $serviceKey -Name Environment -Type MultiString -Value $environment
} else {
    Remove-ItemProperty -Path $serviceKey -Name Environment -ErrorAction SilentlyContinue
}
$fromEnvironment = $environment -like 'Agent__Server__Url=?*'
if (-not $fromEnvironment -and -not $settings.Agent.Server.Url) {
    Write-Host "Installed. Set Agent.Server.Url (and ApiKey) in $config, then: Start-Service $name"
    return
}

Start-Service -Name $name
Write-Host "TellTail agent is running (settings: $config; check: & '$exe' --config '$config' --check)"
