using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Alerts.Webhooks;

namespace TellTail.Alerts;

public static class AlertServices
{
    /// <summary>
    /// Registers alert evaluation, the scheduler (gated by <see cref="IAlertLeadership"/>), rule management and the
    /// notifiers. Needs <c>IEventQuery</c> and the metadata store.
    /// </summary>
    public static IServiceCollection AddAlerts(this IServiceCollection services)
    {
        services.AddOptions<AlertOptions>().BindConfiguration(AlertOptions.SectionName);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAlertLeadership, SingleNodeLeadership>();
        services.AddSingleton<WebhookNotifier>();
        services.AddSingleton<IAlertNotifier>(sp => sp.GetRequiredService<WebhookNotifier>());
        services.AddSingleton<AlertNotifications>();
        services.AddScoped<AlertEvaluator>();
        services.AddScoped<AlertRuleService>();
        services.AddSingleton<AlertRunner>();
        services.AddHostedService<AlertScheduler>();
        return services;
    }
}
