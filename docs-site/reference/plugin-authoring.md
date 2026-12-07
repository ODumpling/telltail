# Writing plugins

A [plugin](/features/plugins) is a program plus a manifest in a folder. TellTail starts the program, one process per instance, and exchanges newline-delimited [JSON-RPC 2.0](https://www.jsonrpc.org/specification) messages with it over standard input and output. Any language that can read and write lines works; .NET plugins can use the `TellTail.Plugins` SDK, which handles the protocol.

## The manifest

`telltail-plugin.json` in the plugin's folder (at most 256 KiB):

```json
{
  "id": "file-output",
  "name": "File output",
  "version": "1.0.0",
  "description": "Appends forwarded events to a file, one CLEF object per line.",
  "protocol": 1,
  "capabilities": ["output"],
  "command": "python3",
  "args": ["file_output.py"],
  "settings": [
    { "name": "path", "label": "File", "type": "string", "required": true, "help": "Relative to the plugin's folder, or absolute." },
    { "name": "format", "label": "Format", "type": "select", "options": ["clef", { "value": "text", "label": "Plain text" }], "default": "clef" }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `id` | Required. 1–64 lower-case letters, digits, `.`, `-` or `_`, starting with a letter or digit. Instances refer to the plugin by it, so keep it across versions; two folders can't share one |
| `name` | Shown in the UI (default: the id), at most 100 characters |
| `version` | Shown in the UI, at most 50 characters. Changing it restarts the plugin's instances |
| `description` | Optional, at most 1000 characters |
| `protocol` | Required: `1` |
| `capabilities` | Required: one or more of `input`, `output`, `notifier` |
| `command` | Required. A file in the plugin's folder (relative path, inside the folder, not a link), or a bare program name such as `dotnet`, `node` or `python3` looked up on the server's `PATH` when the folder has no such file. On Windows, `.exe`, `.cmd` and `.bat` are tried too; on Linux and macOS the file must be executable |
| `args` | Arguments, at most 50. The working directory is the plugin's folder, so relative file names resolve there |
| `settings` | What each instance sets, at most 50 (below) |

Each setting:

| Field | Meaning |
| --- | --- |
| `name` | Required: a letter, then up to 63 letters, digits or `_`. The key in `initialize`'s `settings` |
| `label`, `help` | Shown in the form (default label: the name) |
| `type` | `string` (default), `secret` (a string the API never returns once saved: passwords, tokens), `number`, `boolean` or `select` |
| `required` | An instance can't be saved without it |
| `default` | The value of an instance that sets none, of the setting's type. Not for secrets |
| `options` | `select` only, 1–100: strings, or `{ "value", "label" }` objects |

A manifest that isn't valid is listed with its error under **Settings › Plugins**, and its plugin can't be used until it is fixed.

## Protocol

Each message is one JSON object on one line, UTF-8, ending with `\n` (a `\r` before it is ignored, but counts toward `maxLineBytes`). Both sides send **requests** (with an `id`; the other side answers with a response carrying the same `id`), and **notifications** (no `id`, no answer). Requests can overlap: answer each when it is done, in any order. Write only protocol messages to standard output; standard error is for anything else and goes to the server's log.

Lines from the plugin may be at most `Plugins:MaxLineBytes` bytes (1 MiB by default, sent as `maxLineBytes` in `initialize`); a longer one is skipped and logged. A request that is too long is still answered, with an error whose `data.retry` is `false` and `data.tooLarge` is `true`, when its `id` and `method` are within that many bytes from the start of the line (write them first); a response that is too long fails the server's request. A line that isn't a JSON object, or a message that can't be handled (such as a response whose members have the wrong types), is skipped too. Lines from the server are as long as the events they carry (a forwarding batch is at most `Forwarding:MaxBatchBytes`). Keep reading standard input while you work: a request the server can't finish writing within `Plugins:RequestTimeout` (counted from when its write starts) fails, and the server kills and restarts the plugin (a pipe holds only a few KiB).

### Lifecycle

1. The server starts the process in the plugin's folder with the environment variables `TELLTAIL_PLUGIN_INSTANCE` (the instance's id) and `TELLTAIL_PLUGIN_PROTOCOL` (`1`), and without its own configuration variables.
2. It sends `initialize`. The plugin must answer within `Plugins:StartTimeout`; an error answer, no answer or exiting fails the start.
3. The server sends `events` and `notify` requests; an input sends `events` to the server.
4. To stop the plugin (the instance was changed, disabled or deleted, leadership moved, or the server is stopping), the server sends `shutdown`, waits up to `Plugins:StopTimeout` for the process to exit, then kills it and the processes it started. Closing its standard input means the same. The plugin closing its standard output (it is killed if it doesn't exit within a second), exiting, or not reading its standard input counts as a crash: it is restarted with back-off. Processes it started are killed when it exits (see [Security](/features/plugins#security)).

### `initialize` (server → plugin)

```json
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocol":1,"instanceId":7,"instanceName":"Orders archive","plugin":"file-output","capabilities":["output"],"settings":{"path":"orders.clef","format":"clef"},"maxBatchEvents":1000,"maxLineBytes":1048576,"maxConcurrentRequests":4}}
```

- `capabilities`: what this process should do, the manifest's capabilities minus `input` on a node that isn't the leader. Start an input only when it is listed.
- `settings`: the instance's values, secrets included, with defaults filled in. Settings it doesn't set and that have no default are missing.
- `maxBatchEvents`: the most events an input may send in one `events` message.
- `maxLineBytes`: the longest line the server reads (`Plugins:MaxLineBytes`). An input must keep each `events` message within it, newline excluded: split by size as well as by count, and drop (or shorten) an event that doesn't fit alone.
- `maxConcurrentRequests`: how many `events` requests of an input the server stores at once (see below).

Answer with any object; a `version` in it is shown in the instance's status:

```json
{"jsonrpc":"2.0","id":1,"result":{"name":"file-output","version":"1.0.0"}}
```

Check the settings here and answer with an error if they are unusable: the message shows as the instance's last error.

### `events` (server → output)

A batch of forwarded events, as CLEF objects (`@t`, `@mt`, `@m` (left out for a [message template](/features/log-patterns) that came alone, without its message and properties), `@l`, `@x`, `@i`, `@tr`, `@sp` and the properties, plus `Service`, `Environment` and `Resource`; see [Formats](/operations/forwarding#formats)):

```json
{"jsonrpc":"2.0","id":12,"method":"events","params":{"events":[{"@t":"2026-12-06T10:15:00.123Z","@mt":"Order {OrderId} paid","@l":"Information","OrderId":42,"Service":"shop"}]}}
```

Answer once the batch is delivered (any `result`). Answering with an error, not answering within `Plugins:RequestTimeout` or exiting fails the batch, and forwarding sends it again later (with back-off), so events can arrive more than once. An error with `data.tooLarge` `true` says the batch is too large for the destination (an HTTP 413): forwarding sends fewer events per batch, halving until it fits, and drops an event that is too large alone (counted as `rejected`). An error with `data.retry` `false` means the batch can never be delivered: forwarding drops it (counted as `rejected`) and goes on with the next, so use it only for that, never for an outage. Batches for one instance can overlap when several forwarding outputs use it.

### `notify` (server → notifier)

One alert notification:

```json
{"jsonrpc":"2.0","id":3,"method":"notify","params":{"kind":"firing","delivery":"01938f1e-…","timestamp":1796552100,"channel":{"id":2,"name":"On-call"},"message":{"status":"firing","reminder":false,"text":"[FIRING] …","rule":{…},…}}}
```

- `kind`: `firing`, `resolved` or `test`.
- `delivery`: the same for every attempt of this notification on this channel, to drop repeats.
- `timestamp`: Unix seconds of this attempt.
- `message`: the [webhook payload](/features/dashboards-alerts#webhook-payload), exactly as the built-in webhook channel sends it as its body. To post the same bytes, write the value's raw JSON text, not a re-serialized copy.

Answer once delivered. An error with `data.retry` `false` fails the notification at once; any other failure (an error, no answer within `Plugins:RequestTimeout`, exiting) is retried like a webhook's. For a [grouped rule](/features/dashboards-alerts#grouped-rules), a failed notification counts against the channel, so the rest of that evaluation doesn't send it the other groups' notifications (they go on the next one), unless the error says this notification is too large (`data.tooLarge` `true`): that refuses only this payload, as an HTTP 413 does, and the other groups' are still sent. `data.tooLarge` doesn't change retrying, which `data.retry` decides as for any error: answer `retry` `false` too if sending the same notification again can't succeed.

### `events` (input → server)

An input sends what it produced as CLEF objects, at most `maxBatchEvents` per message and at most `maxLineBytes` bytes per line, as a request:

```json
{"jsonrpc":"2.0","id":1,"method":"events","params":{"events":[{"@t":"2026-12-06T10:15:00Z","@mt":"Queue {Queue} is {Depth} deep","@l":"Warning","Queue":"orders","Depth":5200}]}}
```

The server answers once they are queued for storage, and waits while its ingest queue is full, so waiting for the answer before sending more is all the back-pressure an input needs:

```json
{"jsonrpc":"2.0","id":1,"result":{"accepted":1,"rejected":0,"errors":[]}}
```

`rejected` counts objects that aren't valid CLEF events, listed in `errors` as `{ index, error }` (the first 100). The events are read like [CLEF ingest](/ingest/http), get the resource attributes `telltail.plugin` and `telltail.plugin.instance`, and go through the global parsing pipeline, ingest filters and default redaction rules; `accepted` counts those read, before filters drop any. An error answer means the events may not have been stored (one sent while the plugin is being stopped may still be): sending them again can store them twice.

At most `maxConcurrentRequests` (4) `events` requests of one instance are stored at once, and as many more wait their turn while the server goes on reading (so the plugin's answers to the server's own `events` and `notify` requests still arrive). Beyond that the server stops reading the plugin's output until one is answered, so a plugin that sends without waiting for answers blocks on writing, and its answers to the server wait too: requests to an output or notifier of the same instance can then time out. Keep at most `maxConcurrentRequests` `events` requests outstanding.

`events` can also be sent as a notification (no `id`, no answer, no back-pressure); if more than 4 are being stored at once, the rest are dropped and logged.

### `log` (plugin → server)

A notification that writes a line to the server's log, prefixed with the instance's name:

```json
{"jsonrpc":"2.0","method":"log","params":{"level":"warning","message":"Rate limited; slowing down"}}
```

Levels: `debug`, `information` (default), `warning`, `error`. Lines written to standard error are logged as `information`. Both count toward `Plugins:MaxLogLinesPerMinute`.

### `shutdown` (server → plugin)

```json
{"jsonrpc":"2.0","id":9,"method":"shutdown"}
```

Answer, finish or abandon what is under way, and exit.

### Errors

An error answer:

```json
{"jsonrpc":"2.0","id":12,"error":{"code":-32000,"message":"The endpoint answered 503.","data":{"retry":true}}}
```

| Code | Meaning |
| --- | --- |
| `-32700` | Parse error |
| `-32600` | Invalid request |
| `-32601` | Unknown method (answer this to a request you don't support) |
| `-32602` | Invalid params |
| `-32603` | Internal error |
| `-32000` | The operation failed |

Any `error` other than `null` fails the request: an object's `code`, `message`, `data.retry` and `data.tooLarge` are used when they have the right types, and a string is taken as the message. `data.retry` (default `true`) says whether trying again may succeed. For outputs, `false` drops the batch, and `data.tooLarge` `true` (default `false`) has it split (see above). The message is shown as the instance's last error (or the forwarding output's or channel's), so make it useful and keep secrets out of it.

## Example in Python

The output plugin from the manifest above:

```python
#!/usr/bin/env python3
import json
import sys
import threading
from concurrent.futures import ThreadPoolExecutor

write_lock = threading.Lock()  # one message at a time on standard output
file_lock = threading.Lock()
settings = {}

def send(message):
    line = json.dumps(message, separators=(",", ":")) + "\n"
    with write_lock:
        sys.stdout.write(line)
        sys.stdout.flush()

def answer(id, result=None, error=None, retry=True):
    if error is None:
        send({"jsonrpc": "2.0", "id": id, "result": result or {}})
    else:
        send({"jsonrpc": "2.0", "id": id, "error": {"code": -32000, "message": error, "data": {"retry": retry}}})

def write_events(id, events):
    try:
        with file_lock, open(settings["path"], "a", encoding="utf-8") as f:
            for event in events:
                f.write(json.dumps(event) + "\n")
        answer(id)
    except OSError as e:
        answer(id, error=str(e))

# Requests can overlap: each is handled on a worker, so reading never stops.
workers = ThreadPoolExecutor(max_workers=4)
for line in sys.stdin:
    if not line.strip():
        continue
    message = json.loads(line)
    method, id = message.get("method"), message.get("id")
    if method == "initialize":
        settings = message["params"]["settings"]
        answer(id, {"version": "1.0.0"})
    elif method == "events":
        workers.submit(write_events, id, message["params"]["events"])
    elif method == "shutdown":
        workers.shutdown(wait=True)
        answer(id)
        break
    elif id is not None:
        send({"jsonrpc": "2.0", "id": id, "error": {"code": -32601, "message": f"Unknown method {method}", "data": {"retry": False}}})
```

The main loop only reads and hands requests to worker threads, so a slow file write never stops it from taking the next request (the server kills a plugin that doesn't take a request within `Plugins:RequestTimeout`); the lock keeps the answers from interleaving on standard output. A plugin that sends its own requests (an input) reads the server's responses in the same loop: keep the requests it is waiting for by `id` and complete them there.

## The .NET SDK

The `TellTail.Plugins` library (`src/TellTail.Plugins` in the repository) implements the protocol. Implement any of `IInputPlugin`, `IOutputPlugin` and `INotifierPlugin`, and hand a factory to `PluginRunner`:

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Plugins;

return await PluginRunner.RunAsync(context => new QueueDepth(context.Settings));

sealed class QueueDepth(PluginSettings settings) : IInputPlugin
{
    private readonly string _queue = settings.GetString("queue") ?? throw new InvalidOperationException("Set a queue.");

    public async Task RunAsync(PluginContext context, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var depth = await ReadDepthAsync(cancellationToken);
            var e = PluginEvents.Create(
                "Queue {Queue} is {Depth} deep",
                depth > 1000 ? "Warning" : "Information",
                properties: [new("Queue", _queue), new("Depth", depth)]);
            await context.SendEventsAsync([e], cancellationToken);
        }
    }

    private Task<int> ReadDepthAsync(CancellationToken cancellationToken) => Task.FromResult(0);
}
```

- The factory runs when `initialize` arrives; throwing fails the start with the exception's message.
- `IInputPlugin.RunAsync` starts only when `input` is among the capabilities this process got, and is cancelled on shutdown. Throwing from it ends the process (exit code 1) and the server restarts it.
- `IOutputPlugin.SendAsync` gets each batch; `INotifierPlugin.NotifyAsync` each notification (`MessageUtf8` is the webhook body, byte for byte). Return when delivered, throw to fail: a `PluginRpcException` sets the code, `retry` and `tooLarge` (an output's batch is too large: it is split; a notification is refused, for that group only), any other exception fails with `retry` true.
- `PluginContext.SendEventsAsync` splits the events into messages of at most `MaxBatchEvents` events and `MaxLineBytes` bytes, keeps at most `MaxConcurrentRequests` of them outstanding, and waits for the server. An event too large alone is dropped, counted as rejected and logged. Each message may take up to `PluginContext.EventsTimeout` (5 minutes by default; settable) to be written and answered, after waiting up to as long again for earlier messages to be written, else it throws `TimeoutException`: its events may or may not be stored. Messages go in order; when one fails, the events of the messages before it were stored, so sending the whole list again stores those twice.
- `PluginContext.Log` writes to the server's log. The runner sends `Console.Out` to standard error, so stray writes don't break the protocol.
- A plugin object that is `IAsyncDisposable` or `IDisposable` is disposed when the process stops.

Publish the program with its manifest next to it (`<None Update="telltail-plugin.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />`). With `"command": "dotnet"` and `"args": ["MyPlugin.dll"]` it runs on the host's .NET runtime; a self-contained publish runs without one, with `command` set to the executable's name.

The repository's `plugins/webhook` is a complete example: a notifier and output in about 150 lines.

## Testing locally

- Run the program and type messages: paste an `initialize` line, then `events` or `notify` lines, and read the answers. Nothing should appear on standard output except responses.
- Point a development server at a folder of your own with `Plugins__Path` (or `Plugins:Path` in `appsettings.Development.json`), copy the plugin into a sub-folder, and open **Settings › Plugins**: manifest errors show there. Lower `Plugins:RefreshInterval` to see changes sooner.
- Add an instance, then a forwarding output or alert channel of kind Plugin, and press **Test** on it. An input's events appear on the Events page under `@Resource.telltail.plugin.instance = '<instance name>'`.
- The instance's status shows the last error and restarts; the server's log has the plugin's standard error and `log` lines.
- With the SDK, `PluginRunner.RunAsync(input, output, factory)` runs on streams, so tests can drive a plugin in-process.
