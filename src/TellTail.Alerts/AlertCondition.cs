using System.Globalization;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>Rule conditions: <c>value op threshold</c>.</summary>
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

    /// <summary>Human-readable condition, e.g. <c>count(*) &gt; 10 in 5m</c>.</summary>
    public static string Describe(AlertRule rule, string valueName) =>
        $"{valueName} {Symbol(rule.Operator)} {rule.Threshold.ToString(CultureInfo.InvariantCulture)} in {AlertDuration.Format(rule.Window)}";
}
