using System.Collections.Concurrent;
using System.Diagnostics;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;
using TellTail.Data.ApiKeys;
using TellTail.Data.Pipelines;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// Runs the parsing pipelines on ingested log events: the global pipeline on every event (every format, with or without a
/// key), then the request key's own pipeline. Each processor runs in order on the events its TQL condition matches
/// (tested with <see cref="EventPredicate"/>, as <see cref="IngestFilters"/> are); a processor that fails tags the event
/// with <see cref="Pipeline.ErrorAttribute"/> and the next one runs. Events are never dropped here. Both pipelines share
/// one <see cref="Pipeline.TimeBudget"/> per event.
/// </summary>
/// <remarks>
/// Runs after the minimum level and applied properties, before ingest filters and redaction (so filters and redaction see
/// what the pipelines extracted). Pipelines are compiled once and cached like ingest filters: the global one is reloaded
/// every <see cref="RefreshInterval"/> (other nodes' changes) or at once after a change here; each key's is cached by key
/// id and compared with the JSON the key's pipeline was read from (<see cref="StoredPipeline.Json"/>) on use. A stored
/// processor that no longer compiles (or whose condition doesn't), or that this server can't read
/// (<see cref="UnknownProcessor"/>), is logged once, by position (again after that pipeline changes), and left out. Spans
/// are not processed. The enrichment processors look things up in what <see cref="PipelineServices"/> hold (the GeoIP
/// databases, the user agent parser, the lookup tables cached per node); one whose database or table is missing does
/// nothing (that is logged once), never failing ingest.
/// </remarks>
public sealed partial class ParsingPipelines(
    IServiceScopeFactory scopes,
    IngestFilters filters,
    IngestMetrics metrics,
    PipelineServices enrichment,
    LookupTableCache lookupTables,
    GeoIpDatabases geoIp,
    TimeProvider time,
    ILogger<ParsingPipelines> logger)
{
    public static readonly TimeSpan RefreshInterval = IngestFilters.RefreshInterval;

    /// <summary>How long a pipeline compiled without the store's case mapping is used before its conditions are compiled again.</summary>
    private static readonly TimeSpan InexactRefreshInterval = TimeSpan.FromSeconds(1);

    private static readonly long BudgetTicks = (long)(Pipeline.TimeBudget.TotalSeconds * Stopwatch.Frequency);

    private const string GlobalName = "global";
    private const string KeyName = "key";
    private const int MaxCachedKeys = 1000;
    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<int, Compiled> _keys = new();
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private volatile Compiled? _global;
    private int _generation;

    /// <summary>
    /// A pipeline compiled at <paramref name="At"/> from <paramref name="Json"/>; <paramref name="Steps"/> are its processors'
    /// steps (null: not valid), reused when only the conditions are compiled again; <paramref name="Exact"/> is false when a
    /// condition used the embedded store's case mapping.
    /// </summary>
    private sealed record Compiled(string Json, ProcessorStep?[] Steps, CompiledPipeline Pipeline, bool Exact, DateTimeOffset At);

    /// <summary>The events after the pipelines (<paramref name="events"/> itself when none changed).</summary>
    public async ValueTask<IReadOnlyList<LogEvent>> ApplyAsync(IReadOnlyList<LogEvent> events, ApiKey? key, CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return events;
        }

        var global = await GetGlobalAsync(cancellationToken);
        var own = key is null || key.Pipeline.Count == 0 ? CompiledPipeline.Empty : await GetKeyAsync(key, cancellationToken);
        if (global.IsEmpty && own.IsEmpty)
        {
            return events;
        }

        await PrepareAsync([.. global.Processors.Select(p => p.Type), .. own.Processors.Select(p => p.Type)], cancellationToken);

        var globalCounts = global.IsEmpty ? null : new PipelineCounters(global.Processors.Count);
        var ownCounts = own.IsEmpty ? null : new PipelineCounters(own.Processors.Count);
        Action<CompiledProcessor, Exception> globalFailed = (p, ex) => ConditionFailed(GlobalName, p, ex);
        Action<CompiledProcessor, Exception>? ownFailed = key is null ? null : (p, ex) => ConditionFailed(KeyScope(key.Id), p, ex);
        LogEvent[]? changed = null;
        for (var i = 0; i < events.Count; i++)
        {
            var state = new PipelineEvent(events[i]);
            var deadline = Stopwatch.GetTimestamp() + BudgetTicks;
            if (global.Run(state, globalCounts, conditionFailed: globalFailed, deadline: deadline))
            {
                own.Run(state, ownCounts, conditionFailed: ownFailed, deadline: deadline);
            }

            if (state.Changed)
            {
                changed ??= [.. events];
                changed[i] = state.Event;
            }
        }

        if (globalCounts is not null)
        {
            metrics.PipelineRan(global, globalCounts);
        }

        if (ownCounts is not null)
        {
            metrics.PipelineRan(own, ownCounts);
        }

        return changed ?? events;
    }

    /// <summary>
    /// Runs <paramref name="draft"/> on <paramref name="input"/> (after the saved global pipeline when
    /// <paramref name="asKey"/>), recording what each processor did; nothing is saved or counted. An
    /// <see cref="UnknownProcessor"/> in the draft is left out, as it is from saved pipelines.
    /// </summary>
    /// <exception cref="Exception">A processor or condition isn't valid (checked by the caller first).</exception>
    public async Task<(LogEvent Output, IReadOnlyList<StepTrace> Steps)> TestAsync(
        LogEvent input, IReadOnlyList<PipelineProcessor> draft, bool asKey, CancellationToken cancellationToken)
    {
        var steps = new List<StepTrace>();
        var state = new PipelineEvent(input);

        // A draft's lookup may name a table no saved pipeline uses (so not held): it is read for this test only. Either way
        // it is a temporary view, so an index the draft looks up by is built for this test and never kept with the table.
        var drafted = new Dictionary<string, LookupTableData>(StringComparer.Ordinal);
        foreach (var table in draft.OfType<LookupProcessor>().Select(l => l.Table.Trim()).Distinct(StringComparer.Ordinal))
        {
            if (await lookupTables.GetOrReadAsync(table, cancellationToken) is { } data)
            {
                drafted[table] = data;
            }
        }

        var services = drafted.Count == 0
            ? enrichment
            : new PipelineServices(enrichment.GeoIp, enrichment.UserAgents, new DraftTables(drafted, enrichment.LookupTables), enrichment.MatchTimeout);
        var processors = new List<CompiledProcessor>(draft.Count);
        for (var i = 0; i < draft.Count; i++)
        {
            if (draft[i] is UnknownProcessor)
            {
                continue;
            }

            var condition = draft[i].Condition is { } text ? (await filters.CompileAsync(text, cancellationToken)).Test : null;
            processors.Add(new CompiledProcessor(i, draft[i].Type, PipelineCompiler.Compile(draft[i], time, services), condition, draft[i].IgnoreFailure));
        }

        var global = asKey ? await GetGlobalAsync(cancellationToken) : CompiledPipeline.Empty;
        await PrepareAsync([.. global.Processors.Select(p => p.Type), .. processors.Select(p => p.Type)], cancellationToken);
        var pipeline = new CompiledPipeline(asKey ? KeyName : GlobalName, processors);
        var deadline = Stopwatch.GetTimestamp() + BudgetTicks;
        if (global.Run(state, trace: steps, deadline: deadline))
        {
            pipeline.Run(state, trace: steps, deadline: deadline);
        }
        else
        {
            // The global pipeline used up the time: none of the draft's processors ran.
            pipeline.TraceOutOfTime(steps);
        }

        return (state.Event, steps);
    }

    /// <summary>
    /// Readies what the processors of these types look things up in: the lookup tables' and the GeoIP databases' first
    /// load after startup (waited for a little), and a refresh of the lookup tables started in the background when they
    /// are due (the batch uses the ones held). Never throws but for cancellation.
    /// </summary>
    private async ValueTask PrepareAsync(IReadOnlyList<string> types, CancellationToken cancellationToken)
    {
        if (types.Contains(LookupProcessor.TypeName))
        {
            await lookupTables.WhenReadyAsync(cancellationToken);
        }

        if (types.Contains(GeoIpProcessor.TypeName))
        {
            await geoIp.WhenLoadedAsync(cancellationToken);
        }
    }

    /// <summary>Forgets the cached global pipeline (and which of its processors were warned about), so the next batch reads it again.</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _global = null;
        ForgetWarnings(GlobalName);
    }

    /// <summary>
    /// Why a processor's condition can't be one (it must be a TQL filter testable as events arrive), or null.
    /// </summary>
    internal static string? CheckCondition(string condition) => IngestFilters.Check(condition);

    private static string KeyScope(int keyId) => $"API key {keyId}";

    /// <summary>The JSON a pipeline was read from (cheap), or its JSON.</summary>
    private static string JsonOf(IReadOnlyList<PipelineProcessor> processors) =>
        processors is StoredPipeline stored ? stored.Json : Pipeline.Serialize(processors);

    private bool IsCurrent(Compiled compiled, TimeSpan refresh) =>
        time.GetUtcNow() - compiled.At < (compiled.Exact ? refresh : InexactRefreshInterval);

    private async ValueTask<CompiledPipeline> GetGlobalAsync(CancellationToken cancellationToken)
    {
        if (_global is { } cached && IsCurrent(cached, RefreshInterval))
        {
            return cached.Pipeline;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            if (_global is { } fresh && IsCurrent(fresh, RefreshInterval))
            {
                return fresh.Pipeline;
            }

            var generation = Volatile.Read(ref _generation);
            var at = time.GetUtcNow();
            IReadOnlyList<PipelineProcessor> processors;
            await using (var scope = scopes.CreateAsyncScope())
            {
                processors = await scope.ServiceProvider.GetRequiredService<PipelineService>().GetGlobalAsync(cancellationToken);
            }

            var compiled = await CompileAsync(processors, GlobalName, at, null, _global, cancellationToken);

            // Invalidated meanwhile (saved on this node): what was read may be older than the save, so it isn't kept.
            if (Volatile.Read(ref _generation) == generation)
            {
                _global = compiled;
            }

            return compiled.Pipeline;
        }
        finally
        {
            _reload.Release();
        }
    }

    private async ValueTask<CompiledPipeline> GetKeyAsync(ApiKey key, CancellationToken cancellationToken)
    {
        // The key is read for each request: its compiled pipeline is reused while it was read from the same JSON (compared
        // as text, never serialized again); one compiled without the store's case mapping has its conditions compiled again.
        _keys.TryGetValue(key.Id, out var cached);
        if (cached is not null && (cached.Exact || IsCurrent(cached, TimeSpan.Zero)) && cached.Json == JsonOf(key.Pipeline))
        {
            return cached.Pipeline;
        }

        var compiled = await CompileAsync(key.Pipeline, KeyName, time.GetUtcNow(), key.Id, cached, cancellationToken);
        if (cached is null && _keys.Count >= MaxCachedKeys)
        {
            EvictOne(_keys);
        }

        _keys[key.Id] = compiled;
        return compiled.Pipeline;
    }

    /// <param name="previous">The pipeline compiled before: when it is from the same JSON, its steps are reused and only the conditions are compiled.</param>
    private async ValueTask<Compiled> CompileAsync(
        IReadOnlyList<PipelineProcessor> processors, string name, DateTimeOffset at, int? keyId, Compiled? previous, CancellationToken cancellationToken)
    {
        var scope = keyId is { } id ? KeyScope(id) : GlobalName;
        var json = JsonOf(processors);
        if (previous?.Json != json)
        {
            // Changed (or read anew): a processor edited in place, such as its condition, is warned about again.
            ForgetWarnings(scope);
        }

        PipelineProcessor[] copy = [.. processors];
        var reuse = previous is not null && previous.Json == json && previous.Steps.Length == copy.Length ? previous.Steps : null;
        var steps = new ProcessorStep?[copy.Length];
        var compiled = new List<CompiledProcessor>(copy.Length);
        var exact = true;
        for (var i = 0; i < copy.Length; i++)
        {
            var processor = copy[i];
            if (reuse is not null && reuse[i] is null)
            {
                // Not valid when it was compiled from the same JSON (and logged then).
                continue;
            }

            Func<LogEvent, bool>? condition = null;
            try
            {
                steps[i] = reuse?[i] ?? PipelineCompiler.Compile(processor, time, enrichment);
                if (processor.Condition is { } text)
                {
                    (condition, var storeCase) = await filters.CompileAsync(text, cancellationToken);
                    exact &= storeCase;
                }
            }
            catch (Exception ex) when (ex is PipelineConfigException || IngestFilters.IsInvalid(ex))
            {
                // Logged by position and setting, never by text: patterns and conditions hold values.
                var setting = ex is PipelineConfigException config ? config.Field : "condition";
                Warn(scope, $"invalid\0{i}\0{Pipeline.Serialize([processor])}", () => LogInvalid(scope, i, processor.Type, setting));
                continue;
            }

            compiled.Add(new CompiledProcessor(i, processor.Type, steps[i]!, condition, processor.IgnoreFailure));
        }

        return new Compiled(json, steps, new CompiledPipeline(name, compiled), exact, at);
    }

    private void ConditionFailed(string scope, CompiledProcessor processor, Exception exception) =>
        Warn(
            scope,
            $"condition\0{processor.Index}\0{processor.Type}",
            () => LogConditionFailed(processor.Index, scope, processor.Type, exception.GetType().Name));

    /// <summary>Logs once per <paramref name="scope"/> and <paramref name="what"/> (again once that pipeline changes, or once its entry is evicted, at random, to stay within <see cref="MaxWarned"/>).</summary>
    private void Warn(string scope, string what, Action log)
    {
        var key = $"{scope}\0{what}";
        if (_warned.ContainsKey(key))
        {
            return;
        }

        if (_warned.Count >= MaxWarned)
        {
            EvictOne(_warned);
        }

        if (_warned.TryAdd(key, 0))
        {
            log();
        }
    }

    /// <summary>Forgets the warnings about one pipeline, so they are logged again.</summary>
    private void ForgetWarnings(string scope)
    {
        var prefix = scope + "\0";
        foreach (var (key, _) in _warned)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _warned.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Removes one entry, picked at random, to keep a cache within its bound.</summary>
    private static void EvictOne<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache)
        where TKey : notnull
    {
        var keys = cache.Keys;
        if (keys.Count > 0)
        {
            cache.TryRemove(keys.ElementAt(Random.Shared.Next(keys.Count)), out _);
        }
    }

    /// <summary>The tables a draft pipeline's test read, then the ones held.</summary>
    private sealed class DraftTables(Dictionary<string, LookupTableData> drafted, ILookupTableSource? held) : ILookupTableSource
    {
        public LookupTableData? Find(string name) => drafted.GetValueOrDefault(name) ?? held?.Find(name);

        public void NotIndexed(string name, string keyColumn, bool ignoreCase) => held?.NotIndexed(name, keyColumn, ignoreCase);
    }

    [LoggerMessage(LogLevel.Warning, "Parsing pipeline processors[{Index}] ({Scope}, {Type}) is not valid ({Setting}) and is skipped until it is fixed")]
    private partial void LogInvalid(string scope, int index, string type, string setting);

    [LoggerMessage(LogLevel.Warning, "The condition of parsing pipeline processors[{Index}] ({Scope}, {Type}) failed on an event ({ExceptionType}); the processor didn't run on it")]
    private partial void LogConditionFailed(int index, string scope, string type, string exceptionType);
}
