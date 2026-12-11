# Plugins

A plugin adds a way to get events in or out of TellTail without changing the server. It is a program installed on the server's host that TellTail starts as a separate process and talks to over its standard input and output. A plugin has one or more **capabilities**:

| Capability | What it does | Used by |
| --- | --- | --- |
| `input` | Produces events (polls an API, reads a queue, listens on a port), stored like ingested events | Runs by itself once an instance is enabled |
| `output` | Receives forwarded events | A [forwarding output](/operations/forwarding) of kind **Plugin** |
| `notifier` | Delivers alert notifications | An [alert channel](/features/dashboards-alerts#channels) of kind **Plugin** |

Each running copy of a plugin is an **instance** with its own settings: two instances of a webhook plugin post to two URLs. Plugins run in their own processes, so a plugin that crashes, hangs or leaks memory doesn't take the server with it: TellTail restarts it, and gives up after repeated crashes (see [Status](#status)).

To write one, see [Writing plugins](/reference/plugin-authoring).

## Installing a plugin

Plugins are installed by whoever administers the host, by copying a folder; they can't be uploaded through the UI or the API. Each plugin is a folder directly under the plugins folder, `<Storage:DataPath>/plugins` by default (`Plugins:Path`), with a `telltail-plugin.json` manifest:

```text
/data/plugins/
  webhook/
    telltail-plugin.json
    TellTail.Plugins.Webhook.dll
    ...
```

The manifest names the plugin, its capabilities, the program that starts it and the settings its instances have. **Settings › Plugins** lists the plugins found and the folders that couldn't be loaded, and why (an invalid manifest, a command that can't be found, a second folder with an id already used). The folder is looked at again every `Plugins:RefreshInterval` and whenever the page opens, so a new plugin shows up without a restart.

A folder is refused when it, its manifest or the program it starts is a symbolic link, or when the program would be outside the folder. A manifest's `command` can also be a bare program name such as `dotnet`, `node` or `python3`, found on the server's `PATH` when the folder has no such file; the plugin's own files go in `args`, relative to its folder (the working directory).

### The webhook plugin

The repository has a webhook plugin, `plugins/webhook`: it posts alert notifications (the [built-in webhook channel's](/features/dashboards-alerts#webhook-payload) body and signature, byte for byte) and forwarded events (newline-delimited CLEF) to a URL. It runs with `dotnet`, so the host needs the .NET Runtime 10.0.16 or later on its `PATH`: the Docker image has it; the service packages are self-contained, so install the runtime next to them. Build it into the plugins folder:

```sh
dotnet publish plugins/webhook -c Release -o /data/plugins/webhook
```

In the Docker image, copy the published folder into the `/data/plugins/webhook` volume path. Its settings: `url`, an optional signing `secret`, and `timeoutSeconds` (10 by default, at most 25, so it answers before `Plugins:RequestTimeout`). A notification the URL refuses with a status other than 408, 429 or 5xx fails at once; forwarded events are always retried, as forwarding does for its HTTP outputs, and a 413 has forwarding send fewer events per request.

## Instances

Admins add instances under **Settings › Plugins**: pick a plugin, name the instance and fill in its settings (the form comes from the plugin's manifest). Settings are checked against the manifest when saved. A **secret** setting (a password or token) is write-only: it is never shown again, and saving without a new value keeps it. An instance can be disabled, which stops its process everywhere. An instance whose plugin was removed (from the node that answers) can still be renamed, enabled or disabled; its settings are kept as they are and shown again once the plugin is back. After an upgrade, only the settings the plugin's manifest declares (and not as secrets) are shown: a value saved under a setting it no longer has, or that was a secret when saved, stays hidden.

Saving an instance, enabling or disabling it, or pressing **Restart** restarts its process on every node with the new settings. An instance can't be deleted while a forwarding output or an alert channel uses it. There can be at most 50 instances.

Then use it:

- **Inputs** start as soon as the instance is enabled. Their events go through the same steps as events ingested without an API key: the global [parsing pipeline](/ingest/pipelines), the global [ingest filters](/ingest/filters) and the default [redaction rules](/ingest/redaction) apply, then they are stored, shown in live tail and [forwarded](/operations/forwarding). Each event gets the resource attributes `telltail.plugin` (the plugin's id) and `telltail.plugin.instance` (the instance's name), so `@Resource.telltail.plugin.instance = 'Orders queue'` finds them. When the server can't keep up, the plugin waits: an answer comes once the events are queued for storage, and at most 4 `events` requests of one instance are stored at once (4 more wait their turn; beyond that the server stops reading the plugin's output until one is answered). A message may be at most `Plugins:MaxLineBytes` long; the SDK splits larger lists of events to fit.
- **Outputs**: add a forwarding output of kind **Plugin** and choose the instance. The output keeps everything forwarding does (its filter, the queue on disk, retries with back-off); the plugin receives the batches instead of a URL. A batch the plugin fails, doesn't answer within `Plugins:RequestTimeout`, or can't receive because the instance isn't running is retried like a failed HTTP request. A batch the plugin refuses with `retry` `false` is dropped instead (counted as `rejected`), so it can't hold up the queue; one it says is too large (`tooLarge`, as an HTTP output's 413) is sent again in smaller batches.
- **Notifiers**: add an alert channel of kind **Plugin** and choose the instance. Each notification is retried like a webhook's (`Alerts:Webhook:MaxAttempts`, `Alerts:Webhook:RetryDelay`) unless the plugin says retrying won't help. **Test** sends a test notification through it.

Changing a plugin's files (an upgrade) restarts its instances when its manifest's `version`, `command`, `args` or capabilities change; otherwise press **Restart**.

## Status

Each instance shows the state of its process on the node that answered:

| State | Meaning |
| --- | --- |
| `starting` | Started, waiting for its answer to `initialize` (up to `Plugins:StartTimeout`) |
| `running` | Ready |
| `backoff` | It exited or failed to start; restarting after a delay (`Plugins:RestartDelay`, doubling with each crash in a row up to `Plugins:MaxRestartDelay`) |
| `failed` | It crashed `Plugins:MaxCrashes` times within `Plugins:CrashWindow` (or isn't installed on this node). Not restarted until the instance is saved or **Restart** is pressed |
| `standby` | An input-only plugin on a node that isn't the leader (see [Scaled mode](#scaled-mode)) |
| `stopped` | Disabled |
| `stopping` | Being stopped |

With it: how often it was restarted, the last error and the version the plugin reported. After a process that ran a minute or more crashes, the back-off starts over at `Plugins:RestartDelay`, but the crash still counts toward `Plugins:MaxCrashes` while it is within `Plugins:CrashWindow`.

A plugin's standard error, and the `log` messages it sends, go to the server's log prefixed with the instance's name (at most `Plugins:MaxLogLinesPerMinute` lines a minute per instance; the rest are counted). Lines it writes to standard output that aren't valid messages are skipped and logged. A plugin that stops reading its standard input (a request to it isn't taken within `Plugins:RequestTimeout`) is killed and restarted, as is one that closes its standard output.

## Scaled mode

In [scaled mode](/operations/scaling#scaled-mode) instances are kept in the shared metadata store and each node reads them every `Plugins:RefreshInterval`. Install the plugin on **every** node, at the same path: a node without it marks its instances `failed` (not installed on this node).

- **Inputs** run on the leader only, so events aren't read twice. When leadership moves, the new leader starts them and the old one stops them (a plugin that is also an output or notifier is restarted without its input).
- **Outputs and notifiers** run on every node: each node forwards the events it ingested itself, and alert notifications are sent from the node that evaluates the rules.

`Plugins:Enabled=false` turns plugins off on one node: its forwarding outputs and channels of kind Plugin fail (and retry) there.

## Security

A plugin runs with the same operating system account and network access as the server, so **install only plugins you trust**, as you would any program on the host. TellTail limits what they get from it:

- The process starts in the plugin's folder with the server's environment minus its configuration: variables of the `Section__Key` form (connection strings, sign-in secrets) and `ASPNETCORE_*` and `TELLTAIL*` ones are left out. The plugin gets `TELLTAIL_PLUGIN_INSTANCE` (the instance id) and `TELLTAIL_PLUGIN_PROTOCOL`, and its settings in `initialize`.
- An input's events go through the global parsing pipeline, ingest filters and default redaction rules, never past them; an output receives only the events its forwarding output's filter keeps, after redaction.
- Only Admins see or change plugins and instances, every change is in the [audit log](/operations/security#audit-log), and secret settings are never returned by the API. They are stored in the metadata database like forwarding API keys, so protect it.
- The server's outbound address checks for webhooks (`Alerts:Webhook:*`) don't apply: a plugin makes its own connections, so the webhook plugin can reach any address the host can.
- Lines the plugin writes are capped (`Plugins:MaxLineBytes`), malformed ones skipped, requests time out (writing them included), and stopping a plugin (deleting or disabling the instance, or shutting the server down) kills it and the processes it started if it doesn't exit within `Plugins:StopTimeout`. Processes a plugin started are also killed when it exits by itself: on Windows every process it starts is in a job object of its own; on Linux the plugin starts in a session of its own (through `setsid`, which util-linux and BusyBox provide) and the processes of that session are killed. A child that leaves the session (calling `setsid` itself), and on other systems any child still running after the plugin exited, isn't found. If the server itself is killed outright (no chance to stop), Windows still kills the job's processes; on Linux the plugin gets no signal, but its standard input ends, which stops an SDK plugin (and should stop any plugin), while processes it started are left running.

The plugins folder must be writable only by the account that administers the server, since whoever can write it can run code as the server.

## Configuration

See [Plugins](/reference/configuration#plugins) in the configuration reference.
