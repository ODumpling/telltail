<#
.SYNOPSIS
Installs or upgrades the TellTail agent as a Windows service. Run from the extracted package in an elevated PowerShell:
    .\install.ps1 [-ServerUrl <url>] [-ApiKey <key>] [-GrantRead <folder>, ...] [-InstallDir <path>] [-DataDir <path>]
The service runs as the virtual account "NT SERVICE\TellTailAgent", in the Event Log Readers group. Settings are in
agent.json in the data folder (kept on upgrade; -ServerUrl and -ApiKey fill in a new one), next to the buffer and
checkpoints. The data folder is owned by Administrators and only SYSTEM, Administrators and the service can use it; an
existing one holding files a non-administrator could have put there (or links) is refused. -GrantRead gives the service
read access to log folders it can't read yet.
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

# Owner SID of a file or folder; null when it can't be read.
function Get-OwnerSid([string]$Path) {
    try { (Get-Acl -LiteralPath $Path).GetOwner([System.Security.Principal.SecurityIdentifier]).Value } catch { $null }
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

# Owned by Administrators; SYSTEM and Administrators full control, the service modify; nothing inherited, nobody else.
function Lock-DataFolder([string]$Path) {
    Invoke-Native icacls.exe @($Path, '/setowner', "*$administrators", '/Q')
    Invoke-Native icacls.exe @($Path, '/inheritance:r', '/grant:r', "*${system}:(OI)(CI)F", "*${administrators}:(OI)(CI)F", "*${serviceSid}:(OI)(CI)M", '/Q')
    $acl = Get-Acl -LiteralPath $Path
    $others = @($acl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]) |
        ForEach-Object { $_.IdentityReference.Value } | Where-Object { $_ -notin $system, $administrators, $serviceSid } | Sort-Object -Unique)
    foreach ($sid in $others) { Invoke-Native icacls.exe @($Path, '/remove', "*$sid", '/Q') }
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
if ((Test-Path -LiteralPath $DataDir) -and (Test-Link (Get-Item -LiteralPath $DataDir -Force))) {
    throw "The data folder ($DataDir) is a link (junction or symbolic link); choose a real folder with -DataDir"
}

# Stop first so files are not replaced under a running process.
if ($service) {
    Stop-Service -Name $name -Force
    # Stop-Service can return before the process has exited (e.g. stopped while starting): wait, or files stay locked.
    $ids = @(Get-CimInstance Win32_Process -Filter "Name='$exeName'" |
        Where-Object { $_.ProcessId -eq $service.ProcessId -or $_.ExecutablePath -eq $exe } | ForEach-Object ProcessId)
    if ($ids) {
        Wait-Process -Id $ids -Timeout 60 -ErrorAction SilentlyContinue
        if (Get-Process -Id $ids -ErrorAction SilentlyContinue) { throw "$exeName ($ids) did not exit within 60 s of stopping the service" }
    }
}

if (Test-Path $InstallDir) { Remove-Item -Path $InstallDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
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

# The data folder: locked down before anything in it is used. ProgramData lets any user create folders, so one that
# was there before may have been made (and filled) by someone else: once locked, it is refused if it holds anything an
# untrusted account owns, unless an earlier install had already locked it. Links are refused either way: the steps
# below would change their targets.
$wasLocked = $false
if (Test-Path -LiteralPath $DataDir) {
    $wasLocked = Test-Locked $DataDir
} else {
    New-Item -ItemType Directory -Path $DataDir | Out-Null
}
Lock-DataFolder $DataDir
$trusted = @($system, $administrators, $trustedInstaller, $serviceSid, [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
try { $trusted += @(Get-LocalGroupMember -SID $administrators | ForEach-Object { $_.SID.Value }) } catch { }
$suspect = @(Get-Tree $DataDir | Where-Object { (Test-Link $_) -or (-not $wasLocked -and (Get-OwnerSid $_.FullName) -notin $trusted) })
if ($suspect) {
    throw ("$DataDir holds links, or files not owned by an administrator, so it may not be safe to use: " +
        (($suspect | Select-Object -First 5 | ForEach-Object FullName) -join ', ') +
        ". Check them; then delete them, or take ownership (icacls <path> /setowner *S-1-5-32-544) to trust them, and run this again")
}
Invoke-Native icacls.exe @($DataDir, '/setowner', "*$administrators", '/T', '/Q')
foreach ($item in Get-ChildItem -LiteralPath $DataDir -Force) { Invoke-Native icacls.exe @($item.FullName, '/reset', '/T', '/Q') }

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
Invoke-Native icacls.exe @($config, '/inheritance:r', '/grant:r', "*${system}:F", "*${administrators}:F", "${account}:R", '/Q')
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
