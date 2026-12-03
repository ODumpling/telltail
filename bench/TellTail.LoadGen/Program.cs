using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using TellTail.Bench;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;

// Load generator: drives ingest (CLEF, OTLP/HTTP) or queries (search, aggregate) against a running server and reports
// throughput, latency percentiles and errors. See bench/BASELINE.md.
const string Usage = """
    dotnet run -c Release --project bench/TellTail.LoadGen -- [options]
      --url <url>           server (default http://127.0.0.1:5341)
      --api-key <key>       API key, sent as a bearer token (default: env TELLTAIL_API_KEY)
      --mode <mode>         clef | otlp-logs | otlp-traces | search | aggregate (default clef)
      --encoding <enc>      OTLP body: protobuf | json (default protobuf)
      --rate <n>            requests per second across all workers, 0 = as fast as possible (default 0)
      --concurrency <n>     parallel requests in flight (default 8)
      --batch <n>           events or spans per ingest request (default 100)
      --duration <s>        seconds to run (default 30)
      --query <tql>         search filter / aggregate query (defaults: 'StatusCode >= 500' /
                            'select count(*) group by time(1m), @Level')
    """;

if (args is ["--help" or "-h"])
{
    Console.WriteLine(Usage);
    return 0;
}

Options options;
try
{
    options = Options.Parse(args);
}
catch (Exception ex) when (ex is ArgumentException or FormatException or IndexOutOfRangeException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(Usage);
    return 2;
}

using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = options.Concurrency })
{
    BaseAddress = new Uri(options.Url),
    Timeout = TimeSpan.FromSeconds(60),
};
if (options.ApiKey is { Length: > 0 } key)
{
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
}

using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(options.Duration));
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

Console.WriteLine(
    $"mode={options.Mode} url={options.Url} concurrency={options.Concurrency} rate={(options.Rate > 0 ? $"{options.Rate}/s" : "max")} "
    + $"{(options.IsIngest ? $"batch={options.Batch} " : $"query=\"{options.Query}\" ")}duration={options.Duration}s");

var started = Stopwatch.GetTimestamp();
long ticket = -1;
var workers = Enumerable.Range(0, options.Concurrency).Select(i => Task.Run(() => RunWorker(i))).ToArray();
var results = await Task.WhenAll(workers);
var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;

var latencies = results.SelectMany(r => r.Latencies).Order().ToArray();
var ok = results.Sum(r => r.Ok);
var items = results.Sum(r => r.Items);
var rejected = results.Sum(r => r.Rejected);
var failures = results.SelectMany(r => r.Failures)
    .GroupBy(f => f.Key, f => f.Value)
    .ToDictionary(g => g.Key, g => g.Sum());

Console.WriteLine($"requests: {ok} ok, {failures.Values.Sum()} failed in {elapsed:0.0}s"
    + (failures.Count > 0 ? $" ({string.Join(", ", failures.Select(f => $"{f.Key}: {f.Value}"))})" : ""));
Console.WriteLine($"throughput: {ok / elapsed:0.0} req/s"
    + (options.IsIngest
        ? $", {items / elapsed:0} {(options.Mode == "otlp-traces" ? "spans" : "events")}/s accepted, {rejected} not accepted"
        : ""));
if (latencies.Length > 0)
{
    Console.WriteLine($"latency ms (ok): p50 {Percentile(0.50):0.0}  p90 {Percentile(0.90):0.0}  p99 {Percentile(0.99):0.0}  max {latencies[^1]:0.0}");
}

return ok > 0 ? 0 : 1;

double Percentile(double p) => latencies[Math.Min(latencies.Length - 1, (int)Math.Ceiling(p * latencies.Length) - 1)];

async Task<WorkerResult> RunWorker(int index)
{
    var rng = new Random(index);
    var result = new WorkerResult();
    while (!stop.IsCancellationRequested)
    {
        if (options.Rate > 0)
        {
            // Open schedule: request n is due at n / rate seconds; late workers catch up without sleeping.
            var due = TimeSpan.FromSeconds(Interlocked.Increment(ref ticket) / (double)options.Rate) - Stopwatch.GetElapsedTime(started);
            if (due > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(due, stop.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        using var request = BuildRequest(rng);
        var sent = Stopwatch.GetTimestamp();
        try
        {
            using var response = await http.SendAsync(request, stop.Token);
            var body = await response.Content.ReadAsByteArrayAsync(stop.Token);
            if (response.IsSuccessStatusCode && TryAccepted(body) is { } accepted)
            {
                result.Ok++;
                result.Items += accepted;
                result.Rejected += options.IsIngest ? options.Batch - accepted : 0;
                result.Latencies.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
            }
            else
            {
                result.Fail(response.IsSuccessStatusCode
                    ? "unreadable response"
                    : ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            break; // in flight at the end of the run: not counted
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            result.Fail(ex is HttpRequestException h ? h.HttpRequestError.ToString() : "timeout");
        }
    }

    return result;
}

HttpRequestMessage BuildRequest(Random rng)
{
    var now = DateTimeOffset.UtcNow;
    return options.Mode switch
    {
        "clef" => new HttpRequestMessage(HttpMethod.Post, "ingest/clef")
        {
            Content = Body(SampleData.ClefBatch(rng, options.Batch, now), "application/x-ndjson"),
        },
        "otlp-logs" => new HttpRequestMessage(HttpMethod.Post, "v1/logs")
        {
            Content = Body(OtlpPayload.Encode(SampleData.OtlpLogs(rng, options.Batch, now), options.Encoding), OtlpPayload.ContentType(options.Encoding)),
        },
        "otlp-traces" => new HttpRequestMessage(HttpMethod.Post, "v1/traces")
        {
            Content = Body(OtlpPayload.Encode(SampleData.OtlpTraces(rng, options.Batch, now), options.Encoding), OtlpPayload.ContentType(options.Encoding)),
        },
        "search" => new HttpRequestMessage(HttpMethod.Get, $"api/events?limit=100&filter={Uri.EscapeDataString(options.Query)}"),
        _ => new HttpRequestMessage(HttpMethod.Post, "api/query") { Content = JsonContent.Create(new { query = options.Query }) },
    };
}

// Items the server accepted: CLEF says how many it stored (after the key's minimum level); for OTLP it is the batch
// minus the rejections it reports (partial success), which leave out records a key's minimum level filtered.
int? TryAccepted(byte[] body)
{
    try
    {
        return Accepted(body);
    }
    catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or InvalidEventException)
    {
        return null;
    }
}

int Accepted(byte[] body) => options.Mode switch
{
    "clef" => ClefIngested(body),
    "otlp-logs" => options.Batch
        - (int)(OtlpPayload.Parse<ExportLogsServiceResponse>(body, options.Encoding).PartialSuccess?.RejectedLogRecords ?? 0),
    "otlp-traces" => options.Batch
        - (int)(OtlpPayload.Parse<ExportTraceServiceResponse>(body, options.Encoding).PartialSuccess?.RejectedSpans ?? 0),
    _ => 0,
};

static int ClefIngested(byte[] body)
{
    using var json = JsonDocument.Parse(body);
    return json.RootElement.GetProperty("ingested").GetInt32();
}

static ByteArrayContent Body(byte[] bytes, string contentType) =>
    new(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } };

internal sealed class WorkerResult
{
    public List<double> Latencies { get; } = [];

    public Dictionary<string, long> Failures { get; } = [];

    public long Ok { get; set; }

    public long Items { get; set; }

    public long Rejected { get; set; }

    public void Fail(string reason) => Failures[reason] = Failures.GetValueOrDefault(reason) + 1;
}

internal sealed record Options(
    string Url, string? ApiKey, string Mode, OtlpEncoding Encoding, int Rate, int Concurrency, int Batch, int Duration, string Query)
{
    private static readonly string[] Modes = ["clef", "otlp-logs", "otlp-traces", "search", "aggregate"];

    public bool IsIngest => Mode is "clef" or "otlp-logs" or "otlp-traces";

    public static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            {
                throw new ArgumentException($"Expected '--option value', got '{args[i]}'.");
            }

            values[args[i][2..]] = args[i + 1];
        }

        var mode = Take("mode", "clef");
        if (!Modes.Contains(mode))
        {
            throw new ArgumentException($"Unknown mode '{mode}'.");
        }

        var options = new Options(
            Take("url", "http://127.0.0.1:5341").TrimEnd('/') + "/",
            values.Remove("api-key", out var key) ? key : Environment.GetEnvironmentVariable("TELLTAIL_API_KEY"),
            mode,
            Take("encoding", "protobuf") switch
            {
                "protobuf" => OtlpEncoding.Protobuf,
                "json" => OtlpEncoding.Json,
                var other => throw new ArgumentException($"Unknown encoding '{other}'."),
            },
            Int("rate", 0, min: 0),
            Int("concurrency", 8, min: 1),
            Int("batch", 100, min: 1),
            Int("duration", 30, min: 1),
            Take("query", mode == "aggregate" ? "select count(*) group by time(1m), @Level" : "StatusCode >= 500"));
        if (values.Count > 0)
        {
            throw new ArgumentException($"Unknown option '--{values.Keys.First()}'.");
        }

        return options;

        string Take(string name, string fallback) => values.Remove(name, out var value) ? value : fallback;

        int Int(string name, int fallback, int min)
        {
            var value = int.Parse(Take(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            return value >= min ? value : throw new ArgumentException($"--{name} must be at least {min}.");
        }
    }
}
