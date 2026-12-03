# TellTail service install

Self-contained build: no .NET runtime needed. One process; all data in one folder.

## Linux (systemd)

Needs glibc, systemd and ICU (`libicu` package; most server installs have it).

```sh
tar -xzf telltail-<version>-linux-x64.tar.gz
cd telltail-<version>-linux-x64
sudo ./install.sh
```

- App in `/opt/telltail`, data in `/var/lib/telltail`, runs as system user `telltail` (hardened unit, `Type=notify`).
- Listens on port 5341. Settings: `/etc/telltail/telltail.env` (e.g. `ASPNETCORE_HTTP_PORTS=8080`), then `sudo systemctl restart telltail`.
- Status and logs: `systemctl status telltail` · `journalctl -u telltail`.
- Upgrade: run `install.sh` from the newer package; data is kept.
- Uninstall: `sudo ./uninstall.sh` (keeps data) or `sudo ./uninstall.sh --purge` (deletes data, settings and user).

## Windows (service)

In an elevated PowerShell, from the extracted `telltail-<version>-win-x64` folder:

```powershell
Unblock-File .\install.ps1, .\uninstall.ps1   # if downloaded from the internet
.\install.ps1 -OpenFirewall                   # options: -Port, -InstallDir, -DataDir
```

- App in `C:\Program Files\TellTail`, data in `C:\ProgramData\TellTail`, runs as virtual account `NT SERVICE\TellTail`, restarts on failure.
- Listens on port 5341. `-OpenFirewall` adds an inbound rule for it.
- Settings: service environment (`HKLM\SYSTEM\CurrentControlSet\Services\TellTail\Environment`), then `Restart-Service TellTail`.
- Logs: Windows Event Log (Application, source `TellTail.Server`).
- Upgrade: run `install.ps1` from the newer package; data, folders and settings are kept.
- Uninstall: `.\uninstall.ps1` (keeps data) or `.\uninstall.ps1 -RemoveData`.

If PowerShell blocks scripts, run them with `powershell -ExecutionPolicy Bypass -File .\install.ps1`.

## Check it

```sh
curl http://localhost:5341/health/ready
```

Then open http://localhost:5341 and create the admin account. Setup runs only once, on first visit.
