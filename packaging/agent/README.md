# TellTail agent install

The log shipping agent: reads log files, the systemd journal (Linux) or the Windows event log, buffers them on disk and
sends them to a TellTail server over OTLP or CLEF with an API key. Self-contained: no .NET runtime needed. Full
reference (every setting, inputs, rotation, mappings): the docs site's "Log shipping agent" page.

First create an API key with ingest permission on the server (Settings › API keys).

## Linux (systemd)

Needs glibc, systemd and ICU (`libicu` package).

```sh
tar -xzf telltail-agent-<version>-linux-x64.tar.gz
cd telltail-agent-<version>-linux-x64
sudo ./install.sh --url http://telltail.example.com:5341 --api-key tt_...
```

- App in `/opt/telltail-agent`, settings in `/etc/telltail-agent/agent.json` (from `agent.json` here: the journal and
  `/var/log/*.log`; `0640 root:telltail-agent`, as it holds the key), buffer and checkpoints in `/var/lib/telltail-agent`
  (its `DataPath`).
- Runs as system user `telltail-agent`, in the `systemd-journal` and `adm` groups. Other logs need read access, e.g.
  `sudo setfacl -R -m u:telltail-agent:rX -m d:u:telltail-agent:rX /srv/app/logs`.
- After editing the settings: `sudo systemctl restart telltail-agent`. Logs: `journalctl -u telltail-agent`.
- Check: `sudo -u telltail-agent /opt/telltail-agent/TellTail.Agent --config /etc/telltail-agent/agent.json --check`
- Upgrade: run `install.sh` from the newer package. Uninstall: `sudo ./uninstall.sh [--purge]`.

## Windows (service)

In an elevated PowerShell, from the extracted `telltail-agent-<version>-win-x64` folder:

```powershell
Unblock-File .\install.ps1, .\uninstall.ps1   # if downloaded from the internet
.\install.ps1 -ServerUrl http://telltail.example.com:5341 -ApiKey tt_...   # options: -GrantRead <folders>, -InstallDir, -DataDir
```

- App in `C:\Program Files\TellTail Agent`; settings (`agent.json`, from the one here: Application and System logs,
  warnings and up), buffer and checkpoints in `C:\ProgramData\TellTail Agent`. That folder is owned by Administrators and
  only SYSTEM, Administrators and the service can use it; `install.ps1` refuses an existing one holding links or files
  not owned by an administrator (see the docs site).
- Runs as virtual account `NT SERVICE\TellTailAgent`, in Event Log Readers. `-GrantRead` gives it read access to log
  folders.
- After editing the settings: `Restart-Service TellTailAgent`. Logs: Windows Event Log, Application, source `TellTail.Agent`.
- Upgrade: run `install.ps1` from the newer package. Uninstall: `.\uninstall.ps1 [-RemoveData]`.

If PowerShell blocks scripts, run them with `powershell -ExecutionPolicy Bypass -File .\install.ps1`.

## Settings

`agent.json`, an `Agent` section; environment variables (`Agent__Server__ApiKey=...`) override it.

```json
{
  "Agent": {
    "Server": { "Url": "http://telltail.example.com:5341", "ApiKey": "tt_..." },
    "Inputs": [
      { "Name": "shop", "Type": "file", "Paths": [ "/srv/shop/logs/*.log" ], "Service": "shop" },
      { "Name": "journal", "Type": "journal", "Units": [ "nginx.service" ] }
    ]
  }
}
```

`TellTail.Agent --config agent.json --check` checks the settings, each input and that the server answers.
