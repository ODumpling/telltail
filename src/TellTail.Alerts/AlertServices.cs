using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Alerts.Chat;
using TellTail.Alerts.Email;
using TellTail.Alerts.Webhooks;
using TellTail.Core.Cluster;
using TellTail.Data;

namespace TellTail.Alerts;

public static class AlertServices
{
    /// <summary>
    /// Registers alert evaluation, the scheduler (gated by <see cref="ILeaderElection"/>), rule and channel
    /// management and the notifiers (webhook, Slack, Teams, email). Needs <c>IEventQuery</c> and the metadata store.
    /// </summary>
    public static IServiceCollection AddAlerts(this IServiceCollection services)
    {
        services.AddOptions<AlertOptions>().BindConfiguration(AlertOptions.SectionName);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ILeaderElection, SingleNodeLeaderElection>();
        services.TryAddSingleton<MetadataRestoreGate>();
        services.AddSingleton<AlertHttpSender>();
        services.AddSingleton<IAlertNotifier, WebhookNotifier>();
        services.AddSingleton<IAlertNotifier, SlackNotifier>();
        services.AddSingleton<IAlertNotifier, TeamsNotifier>();
        services.AddSingleton<IAlertNotifier, EmailNotifier>();
        services.AddSingleton<AlertNotifications>();
        services.AddSingleton<AlertDeliveryGate>();
        services.AddScoped<AlertEvaluator>();
        services.AddScoped<AlertRuleService>();
        services.AddScoped<NotificationChannelService>();
        services.AddSingleton<AlertRunner>();
        services.AddHostedService<AlertScheduler>();
        services.AddHostedService<AlertSettingsCheck>();
        return services;
    }
}
