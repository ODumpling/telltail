<#
.SYNOPSIS
Installs or upgrades TellTail as a Windows service. Run from the extracted package in an elevated PowerShell:
    .\install.ps1 [-Port 5341] [-OpenFirewall] [-InstallDir <path>] [-DataDir <path>]
The service runs as the virtual account "NT SERVICE\TellTail". Upgrades keep data, folders and settings.
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TellTail'),
    [string]$DataDir = (Join-Path $env:ProgramData 'TellTail'),
    [ValidateRange(1, 65535)][int]$Port = 5341,
    [switch]$OpenFirewall
)

$ErrorActionPreference = 'Stop'
$name = 'TellTail'
$account = "NT SERVICE\$name"
$exeName = 'TellTail.Server.exe'
$source = Join-Path $PSScriptRoot 'app'
$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"

function Invoke-Native([string]$File, [string[]]$Arguments) {
    $output = & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File $Arguments failed ($LASTEXITCODE): $output" }
}

if (-not (Test-Path (Join-Path $source $exeName))) { throw "$exeName not found in $source" }

# Absolute and normalized (no ..): relative to the current folder, as typed here.
function Resolve-FullPath([string]$Path) { [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)) }

# Upgrade: keep the installed folder and settings (including ones added by hand) unless overridden here.
$service = Get-CimInstance Win32_Service -Filter "Name='$name'"
$settings = [ordered]@{}
if ($service) {
    if (-not $PSBoundParameters.ContainsKey('InstallDir')) { $InstallDir = Split-Path $service.PathName.Trim('"') }
    foreach ($line in @((Get-ItemProperty -Path $serviceKey -Name Environment -ErrorAction SilentlyContinue).Environment)) {
        if ($line) { $key, $value = $line -split '=', 2; $settings[$key] = $value }
    }
}
if ($PSBoundParameters.ContainsKey('DataDir') -or -not $settings.Contains('Storage__DataPath')) { $settings['Storage__DataPath'] = Resolve-FullPath $DataDir }
if ($PSBoundParameters.ContainsKey('Port') -or -not $settings.Contains('ASPNETCORE_HTTP_PORTS')) { $settings['ASPNETCORE_HTTP_PORTS'] = "$Port" }
$ports = $settings['ASPNETCORE_HTTP_PORTS']

# The install folder is replaced wholesale, so it must hold only TellTail.
$InstallDir = Resolve-FullPath $InstallDir
$exe = Join-Path $InstallDir $exeName
# The service resolves a relative data path (e.g. typed into the registry by hand) against its app folder.
$DataDir = $settings['Storage__DataPath']
if (-not [System.IO.Path]::IsPathRooted($DataDir)) { $DataDir = Join-Path $InstallDir $DataDir }
$DataDir = [System.IO.Path]::GetFullPath($DataDir)
if ((Test-Path $InstallDir) -and -not (Test-Path $exe) -and (Get-ChildItem -Path $InstallDir -Force | Select-Object -First 1)) {
    throw "$InstallDir is not empty and is not a TellTail install; choose another -InstallDir"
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
        # Polled by listing processes: Wait-Process needs a handle to the process and, without one (Access is denied), returns at once with an error SilentlyContinue would hide.
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        while ((Get-Process -Id $ids -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
        if (Get-Process -Id $ids -ErrorAction SilentlyContinue) { throw "$exeName ($ids) did not exit within 60 s of stopping the service" }
    }
}

if (Test-Path $InstallDir) { Remove-Item -Path $InstallDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $InstallDir, $DataDir | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force

if ($service) {
    $result = $service | Invoke-CimMethod -MethodName Change -Arguments @{ PathName = "`"$exe`"" }
    if ($result.ReturnValue -ne 0) { throw "Updating the service path failed ($($result.ReturnValue))" }
} else {
    New-Service -Name $name -BinaryPathName "`"$exe`"" -DisplayName $name -Description 'TellTail log server' -StartupType Automatic | Out-Null
}

# Least privilege: a per-service virtual account with write access to the data folder only.
Invoke-Native sc.exe @('config', $name, 'obj=', $account)
Invoke-Native icacls.exe @($DataDir, '/grant', "${account}:(OI)(CI)M")
Invoke-Native icacls.exe @($InstallDir, '/grant', "${account}:(OI)(CI)RX")
# Restart after crashes: 5 s, 5 s, then 60 s; reset the count after a day.
Invoke-Native sc.exe @('failure', $name, 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/60000')

# Event Log source for the service's warnings and errors (creating it needs admin, so do it here).
if (-not [System.Diagnostics.EventLog]::SourceExists('TellTail.Server')) {
    [System.Diagnostics.EventLog]::CreateEventSource('TellTail.Server', 'Application')
}

# Settings use the same environment variables as Docker and systemd.
Set-ItemProperty -Path $serviceKey -Name Environment -Type MultiString -Value @($settings.Keys | ForEach-Object { "$_=$($settings[$_])" })

if ($OpenFirewall) {
    Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -Name $name -DisplayName $name -Direction Inbound -Protocol TCP -LocalPort ($ports -split ';') -Program $exe -Action Allow | Out-Null
}

Start-Service -Name $name
Write-Host "TellTail is running on port $ports (data: $DataDir)"
