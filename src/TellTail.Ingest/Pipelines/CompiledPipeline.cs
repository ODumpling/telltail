using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;

namespace TellTail.Ingest.Pipelines;

/// <summary>
/// One compiled processor: its step, its compiled condition (null runs it on every event; one that can't be compiled is
/// left out of the pipeline by the caller) and where it is (for failure tags and metrics).
/// </summary>
public sealed record CompiledProcessor(int Index, string Type, ProcessorStep Step, Func<LogEvent, bool>? Condition, bool IgnoreFailure);

/// <summary>Per-processor counts over a batch, indexed like <see cref="CompiledPipeline.Processors"/>.</summary>
public sealed class PipelineCounters(int processors)
{
    /// <summary>Events each processor ran on (its condition matched, or it has none).</summary>
    public long[] Runs { get; } = new long[processors];

    /// <summary>Runs that did the processor's work.</summary>
    public long[] Matches { get; } = new long[processors];

    /// <summary>Runs that failed.</summary>
    public long[] Failures { get; } = new long[processors];

    /// <summary><see cref="Stopwatch"/> ticks spent in each processor, its condition included.</summary>
    public long[] Ticks { get; } = new long[processors];

    /// <summary>Runs whose pattern took longer than its time limit (<see cref="PipelineServices.MatchTimeout"/>; counted as failures too).</summary>
    public long[] Timeouts { get; } = new long[processors];

    /// <summary>Events whose time budget ran out in this pipeline (later processors didn't run on them).</summary>
    public long OutOfTime { get; set; }
}

/// <param name="Field">A built-in (<c>@Message</c>) or attribute name.</param>
/// <param name="Before">The value before the step; null when it was missing.</param>
/// <param name="After">The value after; null when it is missing.</param>
public sealed record FieldChange(string Field, JsonElement? Before, JsonElement? After);

/// <summary>What one processor did to the event (the test pane).</summary>
public sealed record StepTrace(string Pipeline, int Index, string Type, StepOutcome Outcome, string? Error, IReadOnlyList<FieldChange> Changes);

/// <summary>
/// A pipeline's processors, compiled; runs them in order on each event. A failing processor tags the event
/// (<see cref="Core.Pipelines.Pipeline.ErrorAttribute"/>) and the next one runs; an event is never dropped.
/// </summary>
/// <param name="Name"><c>global</c> or <c>key</c>, used in failure tags.</param>
public sealed class CompiledPipeline(string name, IReadOnlyList<CompiledProcessor> processors)
{
    /// <summary>The <see cref="StepTrace.Error"/> of a processor that didn't run because the time budget ran out.</summary>
    public const string OutOfTimeError = "time budget exceeded";

    public static readonly CompiledPipeline Empty = new("global", []);

    public string Name { get; } = name;

    public IReadOnlyList<CompiledProcessor> Processors { get; } = processors;

    public bool IsEmpty => Processors.Count == 0;

    /// <summary>
    /// Runs the processors on <paramref name="e"/>. <paramref name="counters"/> (when given) add up what each did;
    /// <paramref name="trace"/> (when given) gets a step per processor; <paramref name="conditionFailed"/> hears of a
    /// condition that threw (the processor is skipped). Once <see cref="Stopwatch.GetTimestamp"/> passes
    /// <paramref name="deadline"/> (the event's <see cref="Core.Pipelines.Pipeline.TimeBudget"/>), no more processors run:
    /// the event is tagged and false is returned (true when every processor had its turn).
    /// </summary>
    public bool Run(
        PipelineEvent e,
        PipelineCounters? counters = null,
        List<StepTrace>? trace = null,
        Action<CompiledProcessor, Exception>? conditionFailed = null,
        long deadline = long.MaxValue)
    {
        for (var i = 0; i < Processors.Count; i++)
        {
            var processor = Processors[i];
            var started = Stopwatch.GetTimestamp();
            if (started > deadline)
            {
                OutOfTime(e, i, counters, trace);
                return false;
            }

            var before = trace is null ? null : e.Snapshot();
            var (outcome, error) = RunOne(processor, e, conditionFailed, out var timedOut);
            if (counters is not null)
            {
                counters.Ticks[i] += Stopwatch.GetTimestamp() - started;
                if (outcome != StepOutcome.Skipped)
                {
                    counters.Runs[i]++;
                }

                if (outcome == StepOutcome.Applied)
                {
                    counters.Matches[i]++;
                }
                else if (outcome == StepOutcome.Failed)
                {
                    counters.Failures[i]++;
                }

                if (timedOut)
                {
                    counters.Timeouts[i]++;
                }
            }

            if (outcome == StepOutcome.Failed && !processor.IgnoreFailure)
            {
                e.AddError($"{Name}[{processor.Index}] {processor.Type}: {error}");
            }

            trace?.Add(new StepTrace(Name, processor.Index, processor.Type, outcome, error, Diff(before!, e.Event)));
        }

        return true;
    }

    /// <summary>The time budget ran out before processor <paramref name="from"/>: it and the ones after it don't run.</summary>
    private void OutOfTime(PipelineEvent e, int from, PipelineCounters? counters, List<StepTrace>? trace)
    {
        e.AddError($"{Name}[{Processors[from].Index}]: {OutOfTimeError}, it and later processors didn't run");
        if (counters is not null)
        {
            counters.OutOfTime++;
        }

        if (trace is not null)
        {
            TraceOutOfTime(trace, from);
        }
    }

    /// <summary>
    /// Adds a skipped step (<see cref="OutOfTimeError"/>) to <paramref name="trace"/> for each processor from
    /// <paramref name="from"/> on: they didn't run because the time budget ran out (here, or in a pipeline before this one).
    /// </summary>
    public void TraceOutOfTime(List<StepTrace> trace, int from = 0)
    {
        for (var i = from; i < Processors.Count; i++)
        {
            trace.Add(new StepTrace(Name, Processors[i].Index, Processors[i].Type, StepOutcome.Skipped, OutOfTimeError, []));
        }
    }

    private static (StepOutcome, string?) RunOne(
        CompiledProcessor processor, PipelineEvent e, Action<CompiledProcessor, Exception>? conditionFailed, out bool timedOut)
    {
        timedOut = false;
        if (processor.Condition is { } condition)
        {
            bool matches;
            try
            {
                matches = condition(e.Event);
            }
            catch (Exception ex)
            {
                conditionFailed?.Invoke(processor, ex);
                matches = false;
            }

            if (!matches)
            {
                return (StepOutcome.Skipped, null);
            }
        }

        try
        {
            var error = processor.Step.Apply(e, out var applied);
            return error is not null ? (StepOutcome.Failed, (string?)error)
                : applied ? (StepOutcome.Applied, null)
                : (StepOutcome.NothingToDo, null);
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
            return (StepOutcome.Failed, "the pattern took too long");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never the message: it may quote the event's values.
            return (StepOutcome.Failed, $"failed ({ex.GetType().Name})");
        }
    }

    /// <summary>The fields that differ between two versions of an event (built-ins, then attributes by name).</summary>
    public static IReadOnlyList<FieldChange> Diff(LogEvent before, LogEvent after)
    {
        if (ReferenceEquals(before, after))
        {
            return [];
        }

        List<FieldChange> changes = [];
        Text(Core.Pipelines.PipelineFields.Timestamp, before.Timestamp.ToString("O", System.Globalization.CultureInfo.InvariantCulture), after.Timestamp.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        Text(Core.Pipelines.PipelineFields.Level, before.Level, after.Level);
        Text(Core.Pipelines.PipelineFields.Message, before.Message, after.Message);
        Text(Core.Pipelines.PipelineFields.MessageTemplate, before.MessageTemplate, after.MessageTemplate);
        Text(Core.Pipelines.PipelineFields.Exception, before.Exception, after.Exception);
        Text(Core.Pipelines.PipelineFields.Service, before.Service, after.Service);
        Text(Core.Pipelines.PipelineFields.Environment, before.Environment, after.Environment);
        Text(Core.Pipelines.PipelineFields.TraceId, before.TraceId, after.TraceId);
        Text(Core.Pipelines.PipelineFields.SpanId, before.SpanId, after.SpanId);
        if (!ReferenceEquals(before.Attributes, after.Attributes))
        {
            foreach (var name in before.Attributes.Keys.Union(after.Attributes.Keys).Order(StringComparer.Ordinal))
            {
                JsonElement? was = before.Attributes.TryGetValue(name, out var b) ? b : null;
                JsonElement? now = after.Attributes.TryGetValue(name, out var a) ? a : null;
                if (was?.GetRawText() != now?.GetRawText() || was?.ValueKind != now?.ValueKind)
                {
                    changes.Add(new FieldChange(name, was, now));
                }
            }
        }

        return changes;

        void Text(string field, string? was, string? now)
        {
            if (was != now)
            {
                changes.Add(new FieldChange(
                    field, was is null ? null : PipelineValues.String(was), now is null ? null : PipelineValues.String(now)));
            }
        }
    }
}
