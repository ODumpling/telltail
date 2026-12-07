using System.Collections.Concurrent;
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
/// with <see cref="Pipeline.ErrorAttribute"/> and the next one runs. Events are never dropped here.
/// </summary>
/// <remarks>
/// Runs after the minimum level and applied properties, before ingest filters and redaction (so filters and redaction see
/// what the pipelines extracted). Pipelines are compiled once and cached like ingest filters: the global one is reloaded
/// every <see cref="RefreshInterval"/> (other nodes' changes) or at once after a change here; each key's is cached by key
/// id and compared with the key's pipeline on use. A stored processor that no longer compiles (or whose condition doesn't)
/// is logged once, by position, and left out. Spans are not processed.
/// </remarks>
public sealed partial class ParsingPipelines(
    IServiceScopeFactory scopes, IngestFilters filters, IngestMetrics metrics, TimeProvider time, ILogger<ParsingPipelines> logger)
{
    public static readonly TimeSpan RefreshInterval = IngestFilters.RefreshInterval;

    /// <summary>How long a pipeline compiled without the store's case mapping is used before it is compiled again.</summary>
    private static readonly TimeSpan InexactRefreshInterval = TimeSpan.FromSeconds(1);

    private const string GlobalName = "global";
    private const string KeyName = "key";
    private const int MaxCachedKeys = 1000;
    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<int, Compiled> _keys = new();
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private volatile Compiled? _global;
    private int _generation;

    /// <summary>A pipeline compiled at <paramref name="At"/>; <paramref name="Exact"/> is false when a condition used the embedded store's case mapping.</summary>
    private sealed record Compiled(string Json, CompiledPipeline Pipeline, bool Exact, DateTimeOffset At);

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

        var globalCounts = global.IsEmpty ? null : new PipelineCounters(global.Processors.Count);
        var ownCounts = own.IsEmpty ? null : new PipelineCounters(own.Processors.Count);
        LogEvent[]? changed = null;
        for (var i = 0; i < events.Count; i++)
        {
            var state = new PipelineEvent(events[i]);
            global.Run(state, globalCounts, conditionFailed: ConditionFailed);
            own.Run(state, ownCounts, conditionFailed: ConditionFailed);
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
    /// <paramref name="asKey"/>), recording what each processor did; nothing is saved or counted.
    /// </summary>
    /// <exception cref="Exception">A processor or condition isn't valid (checked by the caller first).</exception>
    public async Task<(LogEvent Output, IReadOnlyList<StepTrace> Steps)> TestAsync(
        LogEvent input, IReadOnlyList<PipelineProcessor> draft, bool asKey, CancellationToken cancellationToken)
    {
        var steps = new List<StepTrace>();
        var state = new PipelineEvent(input);
        if (asKey)
        {
            (await GetGlobalAsync(cancellationToken)).Run(state, trace: steps);
        }

        var processors = new List<CompiledProcessor>(draft.Count);
        for (var i = 0; i < draft.Count; i++)
        {
            var condition = draft[i].Condition is { } text ? (await filters.CompileAsync(text, cancellationToken)).Test : null;
            processors.Add(new CompiledProcessor(i, draft[i].Type, PipelineCompiler.Compile(draft[i]), condition, draft[i].IgnoreFailure));
        }

        new CompiledPipeline(asKey ? KeyName : GlobalName, processors).Run(state, trace: steps);
        return (state.Event, steps);
    }

    /// <summary>Forgets the cached global pipeline, so the next batch reads it again.</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _global = null;
    }

    /// <summary>
    /// Why a processor's condition can't be one (it must be a TQL filter testable as events arrive), or null.
    /// </summary>
    internal static string? CheckCondition(string condition) => IngestFilters.Check(condition);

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

            var compiled = await CompileAsync(processors, GlobalName, at, cancellationToken);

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
        // The key is read for each request: its compiled pipeline is reused while its processors are the same.
        if (_keys.TryGetValue(key.Id, out var cached)
            && (cached.Exact || IsCurrent(cached, TimeSpan.Zero))
            && cached.Json == Pipeline.Serialize(key.Pipeline))
        {
            return cached.Pipeline;
        }

        var compiled = await CompileAsync(key.Pipeline, KeyName, time.GetUtcNow(), cancellationToken, key.Id);
        if (_keys.Count >= MaxCachedKeys)
        {
            _keys.Clear();
        }

        _keys[key.Id] = compiled;
        return compiled.Pipeline;
    }

    private async ValueTask<Compiled> CompileAsync(
        IReadOnlyList<PipelineProcessor> processors, string name, DateTimeOffset at, CancellationToken cancellationToken, int? keyId = null)
    {
        var scope = keyId is { } id ? $"API key {id}" : "global";
        PipelineProcessor[] copy = [.. processors];
        var compiled = new List<CompiledProcessor>(copy.Length);
        var exact = true;
        for (var i = 0; i < copy.Length; i++)
        {
            var processor = copy[i];
            ProcessorStep step;
            Func<LogEvent, bool>? condition = null;
            try
            {
                step = PipelineCompiler.Compile(processor);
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
                Warn($"invalid\0{scope}\0{i}\0{Pipeline.Serialize([processor])}", () => LogInvalid(scope, i, processor.Type, setting));
                continue;
            }

            compiled.Add(new CompiledProcessor(i, processor.Type, step, condition, processor.IgnoreFailure));
        }

        return new Compiled(Pipeline.Serialize(copy), new CompiledPipeline(name, compiled), exact, at);
    }

    private void ConditionFailed(CompiledProcessor processor, Exception exception) =>
        Warn($"condition\0{processor.Index}\0{processor.Type}", () => LogConditionFailed(processor.Index, processor.Type, exception.GetType().Name));

    private void Warn(string what, Action log)
    {
        if (!_warned.ContainsKey(what) && _warned.Count < MaxWarned && _warned.TryAdd(what, 0))
        {
            log();
        }
    }

    [LoggerMessage(LogLevel.Warning, "Parsing pipeline processors[{Index}] ({Scope}, {Type}) is not valid ({Setting}) and is skipped until it is fixed")]
    private partial void LogInvalid(string scope, int index, string type, string setting);

    [LoggerMessage(LogLevel.Warning, "The condition of parsing pipeline processor {Index} ({Type}) failed on an event ({ExceptionType}); the processor didn't run on it")]
    private partial void LogConditionFailed(int index, string type, string exceptionType);
}
