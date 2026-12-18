using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Alerts.Chat;
using TellTail.Alerts.Email;
using TellTail.Alerts.Issues;
using TellTail.Alerts.Paging;
using TellTail.Alerts.Anomaly;
using TellTail.Alerts.Webhooks;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.Access;

namespace TellTail.Alerts;

public static class AlertServices
{
    /// <summary>
    /// Registers alert evaluation, the scheduler and the anomaly baseline job (gated by <see cref="ILeaderElection"/>), rule and channel
    /// management and the notifiers (webhook, Slack, Teams, email, PagerDuty, Opsgenie, GitHub, Jira). Needs <c>StoreReads</c> (rules read as their user, <see cref="AlertReads"/>) and the metadata store.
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
        services.AddSingleton<IAlertNotifier, PagerDutyNotifier>();
        services.AddSingleton<IAlertNotifier, OpsgenieNotifier>();
        services.AddSingleton<IAlertNotifier, GitHubIssueNotifier>();
        services.AddSingleton<IAlertNotifier, JiraNotifier>();
        services.AddSingleton<AlertNotifications>();
        services.AddSingleton<AlertDeliveryGate>();
        services.TryAddScoped<AccessPolicyService>();
        services.AddScoped<AlertReads>();
        services.AddScoped<AlertEvaluator>();
        services.AddScoped<ErrorGroupAlerts>();
        services.AddScoped<AlertRuleService>();
        services.AddScoped<NotificationChannelService>();
        services.AddSingleton<AlertRunner>();
        services.AddHostedService<AlertScheduler>();
        services.AddScoped<AnomalyBaselines>();
        services.AddSingleton<AnomalyBaselineJob>();
        services.AddHostedService(sp => sp.GetRequiredService<AnomalyBaselineJob>());
        services.AddHostedService<AlertSettingsCheck>();
        return services;
    }
}
