<#
.SYNOPSIS
Installs or upgrades the TellTail agent as a Windows service. Run from the extracted package in an elevated PowerShell:
    .\install.ps1 [-ServerUrl <url>] [-ApiKey <key>] [-GrantRead <folder>, ...] [-InstallDir <path>] [-DataDir <path>]
The service runs as the virtual account "NT SERVICE\TellTailAgent", in the Event Log Readers group. Settings are in
agent.json in the data folder (kept on upgrade; -ServerUrl and -ApiKey fill in a new one), next to the buffer and
checkpoints. -GrantRead gives the service read access to log folders it can't read yet.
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

function Invoke-Native([string]$File, [string[]]$Arguments) {
    $output = & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File $Arguments failed ($LASTEXITCODE): $output" }
}

# Absolute and normalized (no ..): relative to the current folder, as typed here.
function Resolve-FullPath([string]$Path) { [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)) }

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
if ((Test-Path $InstallDir) -and -not (Test-Path $exe) -and (Get-ChildItem -Path $InstallDir -Force | Select-Object -First 1)) {
    throw "$InstallDir is not empty and is not a TellTail agent install; choose another -InstallDir"
}
if (($DataDir.TrimEnd('\') + '\').StartsWith($InstallDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "The data folder ($DataDir) must be outside the install folder ($InstallDir), which upgrades replace"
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
New-Item -ItemType Directory -Force -Path $InstallDir, $DataDir | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force

if (-not (Test-Path $config)) {
    # The template as is, with the values filled in as JSON strings.
    $text = Get-Content -Raw -Path (Join-Path $PSScriptRoot 'agent.json')
    if ($ServerUrl) { $text = $text.Replace('"Url": ""', '"Url": ' + ($ServerUrl | ConvertTo-Json)) }
    if ($ApiKey) { $text = $text.Replace('"ApiKey": ""', '"ApiKey": ' + ($ApiKey | ConvertTo-Json)) }
    [System.IO.File]::WriteAllText($config, $text)
} elseif ($ServerUrl -or $ApiKey) {
    Write-Warning "$config exists and was kept; -ServerUrl and -ApiKey only fill in a new one"
}

$binaryPath = "`"$exe`" --config `"$config`""
if ($service) {
    $result = $service | Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $binaryPath }
    if ($result.ReturnValue -ne 0) { throw "Updating the service path failed ($($result.ReturnValue))" }
} else {
    New-Service -Name $name -BinaryPathName $binaryPath -DisplayName 'TellTail Agent' -Description 'TellTail log shipping agent' -StartupType Automatic | Out-Null
}

# Least privilege: a per-service virtual account that can change only the data folder. The settings file holds the API
# key: the service reads it, administrators manage it, nobody else sees it.
Invoke-Native sc.exe @('config', $name, 'obj=', $account)
Invoke-Native icacls.exe @($DataDir, '/grant', "${account}:(OI)(CI)M")
Invoke-Native icacls.exe @($config, '/inheritance:r', '/grant:r', '*S-1-5-18:F', '*S-1-5-32-544:F', "${account}:R")
Invoke-Native icacls.exe @($InstallDir, '/grant', "${account}:(OI)(CI)RX")
foreach ($folder in $GrantRead) {
    Invoke-Native icacls.exe @((Resolve-FullPath $folder), '/grant', "${account}:(OI)(CI)RX")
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

# Settings can also be service environment variables (Agent__Server__ApiKey=...), which override agent.json. The buffer
# and checkpoints go in the data folder (not the app folder, which upgrades replace); other entries are kept.
$environment = @(@((Get-ItemProperty -Path $serviceKey -Name Environment -ErrorAction SilentlyContinue).Environment) |
    Where-Object { $_ -and -not ($_ -like 'Agent__DataPath=*') })
$environment += "Agent__DataPath=$(Join-Path $DataDir 'data')"
Set-ItemProperty -Path $serviceKey -Name Environment -Type MultiString -Value $environment
$fromEnvironment = $environment -like 'Agent__Server__Url=?*'
$settings = Get-Content -Raw -Path $config | ConvertFrom-Json
if (-not $fromEnvironment -and -not $settings.Agent.Server.Url) {
    Write-Host "Installed. Set Agent.Server.Url (and ApiKey) in $config, then: Start-Service $name"
    return
}

Start-Service -Name $name
Write-Host "TellTail agent is running (settings: $config; check: & '$exe' --config '$config' --check)"
