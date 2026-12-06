using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Collector.Logs.V1;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;
using TellTail.Shipping;

namespace TellTail.Agent.Tests;

/// <summary>A clock tests move by hand (timers still run on real time).</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public ManualTime()
        : this(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero))
    {
    }

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>Collects what inputs buffer; <see cref="Fail"/> makes writes fail like a full disk.</summary>
internal sealed class CapturingSink : IEventSink
{
    private readonly List<LogEvent> _events = [];

    public bool Fail { get; set; }

    public IReadOnlyList<LogEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public IReadOnlyList<string> Messages => Events.Select(e => e.Message).ToList();

    public Task WriteAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        if (Fail)
        {
            throw new IOException("Disk full.");
        }

        lock (_events)
        {
            _events.AddRange(events);
        }

        return Task.CompletedTask;
    }

    public void Clear()
    {
        lock (_events)
        {
            _events.Clear();
        }
    }
}

/// <summary>A temporary folder, deleted afterwards.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "telltail-agent-" + Guid.NewGuid().ToString("N"))).FullName;

    public string this[string name] => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class Inputs
{
    public static InputSettings Settings(InputOptions options, string type = "file")
    {
        options.Type ??= type;
        var config = AgentConfig.Load(
            new AgentOptions { Server = new AgentServerOptions { Url = "http://receiver.example" }, Inputs = [options] },
            AppContext.BaseDirectory,
            out var errors);
        Assert.True(config is not null, string.Join("; ", errors));
        return config.Inputs.Single();
    }

    public static InputContext Context(InputSettings settings, string state, IEventSink sink, TimeProvider time, string? hostName = "test-host") =>
        new(settings, state, hostName, sink, time, NullLogger.Instance);
}

/// <summary>
/// Stands in for the server: records each request (and its events, read back as CLEF or OTLP ingest reads them) and
/// answers with <see cref="Respond"/>.
/// </summary>
internal sealed class FakeReceiver : HttpMessageHandler
{
    private readonly ConcurrentQueue<Received> _requests = new();

    public sealed record Received(Uri Url, string? ContentType, IReadOnlyDictionary<string, string> Headers, IReadOnlyList<LogEvent> Events);

    public Func<Received, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    public IReadOnlyList<Received> Requests => [.. _requests];

    public IReadOnlyList<LogEvent> Accepted => _requests.Where(r => r.Headers.ContainsKey("x-test-accepted")).SelectMany(r => r.Events).ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var contentType = request.Content?.Headers.ContentType?.MediaType;
        IReadOnlyList<LogEvent> events = contentType == ForwardingEncoding.OtlpContentType
            ? OtlpLogNormalizer.Normalize(ExportLogsServiceRequest.Parser.ParseFrom(body), DateTimeOffset.UtcNow).Events
            : (await ClefReader.ReadAsync(new MemoryStream(body), DateTimeOffset.UtcNow, cancellationToken)).Events;
        var response = Respond(new Received(request.RequestUri!, contentType, headers, events));
        if (response.IsSuccessStatusCode)
        {
            headers["x-test-accepted"] = "1";
        }

        _requests.Enqueue(new Received(request.RequestUri!, contentType, headers, events));
        return response;
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, string because, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting: {because}");
            }

            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Awaits <paramref name="task"/> (its result or exception), failing rather than hanging when it doesn't end. The test
    /// run being cancelled meanwhile fails too, rather than surfacing as an <see cref="OperationCanceledException"/> that a
    /// test expecting the task to be cancelled would take for the task's own.
    /// </summary>
    public static async Task<T> EndedAsync<T>(Task<T> task, string what, int seconds = 30)
    {
        await EndedAsync((Task)task, what, seconds);
        return await task;
    }

    /// <inheritdoc cref="EndedAsync{T}"/>
    public static async Task EndedAsync(Task task, string what, int seconds = 30)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            if (!task.IsCompleted)
            {
                Assert.Fail(ex is TimeoutException
                    ? $"Timed out after {seconds} s waiting for {what} to end"
                    : $"The test run was cancelled while waiting for {what} to end");
            }

            // Ended meanwhile: its own outcome.
            await task;
        }
    }
}
