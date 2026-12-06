# TellTail.Plugins

SDK for [TellTail](https://github.com/ODumpling/telltail) plugins. A plugin is a program the TellTail server starts as a
separate process and talks to over standard input and output (newline-delimited JSON-RPC 2.0). It can be an **input**
(produces log events), an **output** (receives forwarded events) and/or a **notifier** (delivers alert notifications).

```csharp
using TellTail.Plugins;

return await PluginRunner.RunAsync(context => new MyPlugin(context));

sealed class MyPlugin(PluginContext context) : IOutputPlugin
{
    public Task SendAsync(IReadOnlyList<System.Text.Json.JsonElement> events, CancellationToken cancellationToken)
    {
        context.Log(PluginLogLevel.Information, $"Got {events.Count} events");
        return Task.CompletedTask;
    }
}
```

Next to the program, a `telltail-plugin.json` manifest names the plugin, its capabilities, the command that starts it
and its settings. See the plugin author guide in the TellTail docs for the manifest and the full wire protocol (plugins
can be written in any language).
