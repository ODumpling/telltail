<#
.SYNOPSIS
Removes the TellTail agent Windows service and app. Its settings, buffer and checkpoints are kept unless -RemoveData is
given, which deletes the agent's own files from the data folder (other files there are kept, and so is the folder
then). Run elevated:
    .\uninstall.ps1 [-RemoveData]
Folders default to the ones the installed service uses.
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TellTail Agent'),
    [string]$DataDir = (Join-Path $env:ProgramData 'TellTail Agent'),
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$name = 'TellTailAgent'
$exeName = 'TellTail.Agent.exe'

# Absolute and normalized (no '..'): relative to the current folder, as typed here.
function Resolve-FullPath([string]$Path) { [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)) }
function Test-Inside([string]$Path, [string]$Folder) { ($Path.TrimEnd('\') + '\').StartsWith($Folder.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) }

$service = Get-CimInstance Win32_Service -Filter "Name='$name'"
if ($service) {
    if (-not $PSBoundParameters.ContainsKey('InstallDir') -and $service.PathName -match '^"([^"]+)"') { $InstallDir = Split-Path $Matches[1] }
    if (-not $PSBoundParameters.ContainsKey('DataDir') -and $service.PathName -match '--config "([^"]+)"') { $DataDir = Split-Path $Matches[1] }
}

$InstallDir = Resolve-FullPath $InstallDir
$DataDir = Resolve-FullPath $DataDir
if ($DataDir.TrimEnd('\') -eq $InstallDir.TrimEnd('\')) {
    throw "The data folder is the install folder ($InstallDir); remove the agent from it by hand"
}

if ($service) {
    Stop-Service -Name $name -Force
    # Stop-Service can return before the process has exited: wait, or the app folder stays locked.
    $exe = Join-Path $InstallDir $exeName
    $ids = @(Get-CimInstance Win32_Process -Filter "Name='$exeName'" |
        Where-Object { $_.ProcessId -eq $service.ProcessId -or $_.ExecutablePath -eq $exe } | ForEach-Object ProcessId)
    if ($ids) {
        # Polled by listing processes: Wait-Process needs a handle to the process and, without one (Access is denied), returns at once with an error SilentlyContinue would hide.
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        while ((Get-Process -Id $ids -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
        if (Get-Process -Id $ids -ErrorAction SilentlyContinue) { throw "$exeName ($ids) did not exit within 60 s of stopping the service" }
    }
    $output = & sc.exe delete $name
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete $name failed ($LASTEXITCODE): $output" }
}
try {
    Remove-LocalGroupMember -SID 'S-1-5-32-573' -Member "NT SERVICE\$name"
} catch [Microsoft.PowerShell.Commands.MemberNotFoundException], [Microsoft.PowerShell.Commands.PrincipalNotFoundException] {
}

# Only delete a folder that holds an agent install, and never the data folder with it.
if (Test-Path -LiteralPath (Join-Path $InstallDir $exeName)) {
    if (Test-Inside $DataDir $InstallDir) {
        Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { -not (Test-Inside $DataDir $_.FullName) } | Remove-Item -Recurse -Force
    } else {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }
}

if (-not $RemoveData) {
    Write-Host "TellTail agent removed. Settings, buffer and checkpoints kept in $DataDir (remove with -RemoveData)."
    return
}

if (-not (Test-Path -LiteralPath $DataDir)) {
    Write-Host 'TellTail agent removed.'
    return
}

# Only what the agent writes, by name: the settings file, and in data\ (the DataPath install.ps1 sets) the lock, the
# buffer and the inputs' checkpoints.
$settings = Join-Path $DataDir 'agent.json'
if (Test-Path -LiteralPath $settings -PathType Leaf) { Remove-Item -LiteralPath $settings -Force }
$data = Join-Path $DataDir 'data'
$lock = Join-Path $data 'agent.lock'
if (Test-Path -LiteralPath $lock -PathType Leaf) { Remove-Item -LiteralPath $lock -Force }
foreach ($folder in 'buffer', 'inputs') {
    $path = Join-Path $data $folder
    if (Test-Path -LiteralPath $path -PathType Container) { Remove-Item -LiteralPath $path -Recurse -Force }
}
if ((Test-Path -LiteralPath $data -PathType Container) -and -not (Get-ChildItem -LiteralPath $data -Force | Select-Object -First 1)) {
    Remove-Item -LiteralPath $data -Force
}

if (Get-ChildItem -LiteralPath $DataDir -Force | Select-Object -First 1) {
    Write-Host "TellTail agent removed, including its data. $DataDir also holds other files, which were kept."
} else {
    Remove-Item -LiteralPath $DataDir -Force
    Write-Host 'TellTail agent removed, including its data.'
}
