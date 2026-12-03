using System.Collections.Concurrent;
using TellTail.Core.Redaction;
using TellTail.Data.ApiKeys;
using TellTail.Data.Redaction;
using TellTail.Ingest.Redaction;

namespace TellTail.Server;

/// <summary>
/// The compiled redaction rules for an ingest request: the request key's rules over the default rules. Default rules are
/// cached and reloaded every <see cref="RefreshInterval"/> (other nodes' changes) or at once after a change here; compiled
/// rule sets are cached by content, so a request only compiles rules it hasn't seen.
/// </summary>
public sealed class IngestRedaction(IServiceScopeFactory scopes, TimeProvider time)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    private const int MaxCachedSets = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<string, RedactionRuleSet> _sets = new(StringComparer.Ordinal);
    private volatile Loaded? _defaults;

    private sealed record Loaded(RedactionRuleSet Rules, DateTimeOffset At);

    public async ValueTask<Redactor> GetAsync(ApiKey? key, CancellationToken cancellationToken)
    {
        var defaults = await GetDefaultsAsync(cancellationToken);
        var keyRules = key is null || key.RedactionRules.Count == 0 ? RedactionRuleSet.Empty : Compile(key.RedactionRules);
        return new Redactor(keyRules, defaults);
    }

    /// <summary>Forgets the cached default rules, so the next request reads them again.</summary>
    public void Invalidate() => _defaults = null;

    private async ValueTask<RedactionRuleSet> GetDefaultsAsync(CancellationToken cancellationToken)
    {
        if (_defaults is { } cached && time.GetUtcNow() - cached.At < RefreshInterval)
        {
            return cached.Rules;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            if (_defaults is { } fresh && time.GetUtcNow() - fresh.At < RefreshInterval)
            {
                return fresh.Rules;
            }

            var at = time.GetUtcNow();
            await using var scope = scopes.CreateAsyncScope();
            var rules = await scope.ServiceProvider.GetRequiredService<RedactionSettingsService>().GetDefaultsAsync(cancellationToken);
            var loaded = new Loaded(Compile(rules), at);
            _defaults = loaded;
            return loaded.Rules;
        }
        finally
        {
            _reload.Release();
        }
    }

    private RedactionRuleSet Compile(IReadOnlyList<RedactionRule> rules)
    {
        if (rules.Count == 0)
        {
            return RedactionRuleSet.Empty;
        }

        var cacheKey = string.Join('\n', rules.Select(r => $"{(int)r.Action}{r.Pattern}"));
        if (_sets.TryGetValue(cacheKey, out var set))
        {
            return set;
        }

        if (_sets.Count >= MaxCachedSets)
        {
            _sets.Clear();
        }

        return _sets.GetOrAdd(cacheKey, _ => new RedactionRuleSet(rules));
    }
}
