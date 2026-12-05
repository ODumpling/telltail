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

$service = Get-CimInstance Win32_Service -Filter "Name='$name'"
if ($service) {
    if (-not $PSBoundParameters.ContainsKey('InstallDir')) { $InstallDir = Split-Path $service.PathName.Trim('"') }
    $environment = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -Name Environment -ErrorAction SilentlyContinue).Environment
    $dataSetting = @($environment) -like 'Storage__DataPath=*' | Select-Object -First 1
    if ($dataSetting -and -not $PSBoundParameters.ContainsKey('DataDir')) { $DataDir = ($dataSetting -split '=', 2)[1] }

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

function Resolve-FullPath([string]$Path) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path) }
function Test-Inside([string]$Path, [string]$Folder) { ($Path.TrimEnd('\') + '\').StartsWith($Folder.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) }

$InstallDir = Resolve-FullPath $InstallDir
# The service resolves a relative data path (e.g. typed into the registry by hand) against its app folder.
if (-not $PSBoundParameters.ContainsKey('DataDir') -and -not [System.IO.Path]::IsPathRooted($DataDir)) {
    $DataDir = [System.IO.Path]::GetFullPath((Join-Path $InstallDir $DataDir))
}
$DataDir = Resolve-FullPath $DataDir

# Only delete a folder that holds a TellTail install, and never the data folder with it.
if (Test-Path -LiteralPath (Join-Path $InstallDir 'TellTail.Server.exe')) {
    if ($DataDir.TrimEnd('\') -eq $InstallDir.TrimEnd('\')) {
        throw "The data folder is the install folder ($InstallDir); remove TellTail's files from it by hand"
    } elseif (Test-Inside $DataDir $InstallDir) {
        Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { -not (Test-Inside $DataDir $_.FullName) } | Remove-Item -Recurse -Force
    } else {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }
}

if ($RemoveData) {
    # Only TellTail's own files and folders: the data folder may hold other files too.
    $own = 'hot.duckdb', 'hot.duckdb.*', 'telltail.db', 'telltail.db-*', 'store.lock', 'segments', 'keys', 'migration'
    if (Test-Path -LiteralPath $DataDir) {
        Get-ChildItem -LiteralPath $DataDir -Force | Where-Object { $item = $_.Name; @($own | Where-Object { $item -like $_ }).Count -gt 0 } |
            Remove-Item -Recurse -Force
        if (Get-ChildItem -LiteralPath $DataDir -Force | Select-Object -First 1) {
            Write-Host "TellTail removed, including its data. $DataDir also holds other files, which were kept."
        } else {
            Remove-Item -LiteralPath $DataDir -Force
            Write-Host 'TellTail removed, including data.'
        }
    } else {
        Write-Host 'TellTail removed.'
    }
} else {
    Write-Host "TellTail removed. Data kept in $DataDir (remove with -RemoveData)."
}
