<#
.SYNOPSIS
Removes the TellTail Windows service and app. Data is kept unless -RemoveData is given. Run elevated:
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
    $output = & sc.exe delete $name
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete $name failed ($LASTEXITCODE): $output" }
}
Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule

# Only delete a folder that holds a TellTail install.
if (Test-Path (Join-Path $InstallDir 'TellTail.Server.exe')) { Remove-Item -Path $InstallDir -Recurse -Force }

if ($RemoveData) {
    if (Test-Path $DataDir) { Remove-Item -Path $DataDir -Recurse -Force }
    Write-Host 'TellTail removed, including data.'
} else {
    Write-Host "TellTail removed. Data kept in $DataDir (remove with -RemoveData)."
}
