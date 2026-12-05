<#
.SYNOPSIS
Removes the TellTail Windows service and app. Data is kept unless -RemoveData is given, which deletes TellTail's own
files from the data folder (other files there are kept, and so is the folder then). Run elevated:
    .\uninstall.ps1 [-RemoveData]
Folders default to the ones the installed service uses.
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TellTail'),
    [string]$DataDir = (Join-Path $env:ProgramData 'TellTail'),
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$name = 'TellTail'

# Absolute and normalized (no '..'): relative to the current folder, as typed here.
function Resolve-FullPath([string]$Path) { [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)) }
function Test-Inside([string]$Path, [string]$Folder) { ($Path.TrimEnd('\') + '\').StartsWith($Folder.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) }

$service = Get-CimInstance Win32_Service -Filter "Name='$name'"
$dataFromService = $false
if ($service) {
    if (-not $PSBoundParameters.ContainsKey('InstallDir')) { $InstallDir = Split-Path $service.PathName.Trim('"') }
    $environment = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -Name Environment -ErrorAction SilentlyContinue).Environment
    $dataSetting = @($environment) -like 'Storage__DataPath=*' | Select-Object -First 1
    if ($dataSetting -and -not $PSBoundParameters.ContainsKey('DataDir')) { $DataDir = ($dataSetting -split '=', 2)[1]; $dataFromService = $true }
}

$InstallDir = Resolve-FullPath $InstallDir
# The service resolves a relative data path (e.g. typed into the registry by hand) against its app folder.
if ($dataFromService -and -not [System.IO.Path]::IsPathRooted($DataDir)) { $DataDir = Join-Path $InstallDir $DataDir }
$DataDir = Resolve-FullPath $DataDir
# Checked before anything is removed: the service's settings are what locate the folders.
if ($DataDir.TrimEnd('\') -eq $InstallDir.TrimEnd('\')) {
    throw "The data folder is the install folder ($InstallDir); remove TellTail from it by hand"
}

if ($service) {
    Stop-Service -Name $name -Force
    # Stop-Service can return before the process has exited: wait, or the app folder stays locked.
    $exe = Join-Path $InstallDir 'TellTail.Server.exe'
    $ids = @(Get-CimInstance Win32_Process -Filter "Name='TellTail.Server.exe'" |
        Where-Object { $_.ProcessId -eq $service.ProcessId -or $_.ExecutablePath -eq $exe } | ForEach-Object ProcessId)
    if ($ids) {
        Wait-Process -Id $ids -Timeout 60 -ErrorAction SilentlyContinue
        if (Get-Process -Id $ids -ErrorAction SilentlyContinue) { throw "TellTail.Server.exe ($ids) did not exit within 60 s of stopping the service" }
    }
    $output = & sc.exe delete $name
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete $name failed ($LASTEXITCODE): $output" }
}
Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule

# Only delete a folder that holds a TellTail install, and never the data folder with it.
if (Test-Path -LiteralPath (Join-Path $InstallDir 'TellTail.Server.exe')) {
    if (Test-Inside $DataDir $InstallDir) {
        Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { -not (Test-Inside $DataDir $_.FullName) } | Remove-Item -Recurse -Force
    } else {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }
}

if (-not $RemoveData) {
    Write-Host "TellTail removed. Data kept in $DataDir (remove with -RemoveData)."
    return
}

if (-not (Test-Path -LiteralPath $DataDir)) {
    Write-Host 'TellTail removed.'
    return
}

# Only what TellTail writes, by name: the data folder may hold other files, also in folders named like TellTail's.
foreach ($file in 'hot.duckdb', 'hot.duckdb.wal', 'telltail.db', 'telltail.db-wal', 'telltail.db-shm', 'telltail.db-journal', 'store.lock') {
    $path = Join-Path $DataDir $file
    if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
}
# DuckDB's own spill folder.
$spill = Join-Path $DataDir 'hot.duckdb.tmp'
if (Test-Path -LiteralPath $spill -PathType Container) { Remove-Item -LiteralPath $spill -Recurse -Force }
$ownFiles = [ordered]@{ 'keys' = 'key-*.xml'; 'migration' = 'clickhouse.*'; 'segments\events' = 'seg-*'; 'segments\spans' = 'seg-*' }
foreach ($folder in $ownFiles.Keys) {
    $path = Join-Path $DataDir $folder
    if (Test-Path -LiteralPath $path -PathType Container) {
        Get-ChildItem -LiteralPath $path -Recurse -File -Force -Filter $ownFiles[$folder] | Remove-Item -Force
    }
}
# Then the folders left empty, deepest first.
foreach ($folder in 'keys', 'migration', 'segments') {
    $path = Join-Path $DataDir $folder
    if (Test-Path -LiteralPath $path -PathType Container) {
        @(Get-ChildItem -LiteralPath $path -Recurse -Directory -Force) + @(Get-Item -LiteralPath $path -Force) |
            Sort-Object { $_.FullName.Length } -Descending |
            Where-Object { -not (Get-ChildItem -LiteralPath $_.FullName -Force | Select-Object -First 1) } |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
    }
}

if (Get-ChildItem -LiteralPath $DataDir -Force | Select-Object -First 1) {
    Write-Host "TellTail removed, including its data. $DataDir also holds other files, which were kept."
} else {
    Remove-Item -LiteralPath $DataDir -Force
    Write-Host 'TellTail removed, including data.'
}
