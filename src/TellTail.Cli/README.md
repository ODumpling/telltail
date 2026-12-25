# telltail

Command-line client for [TellTail](https://github.com/ODumpling/telltail), the self-hosted structured logging and tracing
server: search, tail, query and ingest log events, manage signals, dashboards, alerts and API keys, and export and
import them as templates (config as code).

```sh
dotnet tool install --global TellTail.Cli

telltail login --server https://logs.example.com     # user name + password: saves an access token for this machine
telltail search "@Level = 'Error'" --range 1h
telltail tail "Service = 'api'"
telltail query "select count(*) group by @Level" --range 1d
some-app 2>&1 | telltail ingest --api-key "$TELLTAIL_API_KEY"
telltail signals list
telltail templates export --dir templates            # signals, dashboards, channels, alerts, rollups and reports as files, for git
```

Credentials come from `--token` / `TELLTAIL_TOKEN` or a profile saved by `telltail login`; the server from `--server` /
`TELLTAIL_SERVER` or the profile. Run `telltail --help` for every command, and see the CLI guide in the TellTail docs.
