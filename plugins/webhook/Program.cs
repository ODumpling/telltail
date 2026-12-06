using TellTail.Plugins;
using TellTail.Plugins.Webhook;

return await PluginRunner.RunAsync(context => new WebhookPlugin(context.Settings));
