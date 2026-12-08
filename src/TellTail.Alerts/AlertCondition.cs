using System.Globalization;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// Rule conditions: <c>value op threshold</c>, or (<see cref="AlertConditionKind.Anomaly"/>) a deviation from the
/// rule's baseline (<see cref="Anomaly.AnomalyModel"/>).
/// </summary>
public static class AlertCondition
{
    public static bool IsMet(AlertOperator op, double value, double threshold) => op switch
    {
        AlertOperator.GreaterThan => value > threshold,
        AlertOperator.GreaterThanOrEqual => value >= threshold,
        AlertOperator.LessThan => value < threshold,
        AlertOperator.LessThanOrEqual => value <= threshold,
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    public static string Symbol(AlertOperator op) => op switch
    {
        AlertOperator.GreaterThan => ">",
        AlertOperator.GreaterThanOrEqual => ">=",
        AlertOperator.LessThan => "<",
        AlertOperator.LessThanOrEqual => "<=",
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    public static AlertOperator? Parse(string? symbol) => symbol?.Trim() switch
    {
        ">" => AlertOperator.GreaterThan,
        ">=" => AlertOperator.GreaterThanOrEqual,
        "<" => AlertOperator.LessThan,
        "<=" => AlertOperator.LessThanOrEqual,
        _ => null,
    };

    /// <summary><c>both</c>, <c>above</c> or <c>below</c>.</summary>
    public static string Name(AnomalyDirection direction) => direction switch
    {
        AnomalyDirection.Above => "above",
        AnomalyDirection.Below => "below",
        _ => "both",
    };

    public static AnomalyDirection? ParseDirection(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        null or "" or "both" => AnomalyDirection.Both,
        "above" => AnomalyDirection.Above,
        "below" => AnomalyDirection.Below,
        _ => null,
    };

    /// <summary>
    /// The operator a grouped rule's groups are ordered by (furthest past it first, so a cap keeps those): the rule's
    /// own, or for an anomaly rule the highest values first (lowest for one that fires only below its baseline).
    /// </summary>
    public static AlertOperator OrderOperator(AlertRule rule) => rule.Condition != AlertConditionKind.Anomaly ? rule.Operator
        : rule.AnomalyDirection == AnomalyDirection.Below ? AlertOperator.LessThan : AlertOperator.GreaterThan;

    /// <summary>
    /// Human-readable condition, e.g. <c>count(*) &gt; 10 in 5m</c>, or for an anomaly rule
    /// <c>count(*) deviates from baseline by &gt; 3× spread (above or below) in 5m</c>.
    /// </summary>
    public static string Describe(AlertRule rule, string valueName)
    {
        if (rule.Condition != AlertConditionKind.Anomaly)
        {
            return $"{valueName} {Symbol(rule.Operator)} {rule.Threshold.ToString(CultureInfo.InvariantCulture)} in {AlertDuration.Format(rule.Window)}";
        }

        var direction = rule.AnomalyDirection switch
        {
            AnomalyDirection.Above => "above",
            AnomalyDirection.Below => "below",
            _ => "above or below",
        };
        var least = rule.AnomalyMinDeviation > 0 ? $", by at least {rule.AnomalyMinDeviation.ToString(CultureInfo.InvariantCulture)}" : "";
        return $"{valueName} deviates from baseline by > {rule.AnomalySensitivity.ToString(CultureInfo.InvariantCulture)}× spread ({direction}{least}) in {AlertDuration.Format(rule.Window)}";
    }

    /// <summary>A number for messages: up to 6 significant digits (<c>120</c>, <c>0.183333</c>).</summary>
    public static string Number(double value) => value.ToString("G6", CultureInfo.InvariantCulture);
}
