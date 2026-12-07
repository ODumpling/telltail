using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Profiles.V1Development;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Data.Users;

namespace TellTail.IntegrationTests;

/// <summary><c>POST /ingest/pprof</c>, <c>POST /v1development/profiles</c> and who may read profiles.</summary>
public sealed class ProfileIngestTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    internal static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    internal const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string SpanId = "00f067aa0ba902b7";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    private static byte[] Fixture => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "cpu.pb.gz"));

    public static TheoryData<string> Bodies => new() { "gzip-body", "content-encoding", "raw", "multipart" };

    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task A_pprof_profile_is_stored_however_it_is_sent(string how)
    {
        var service = Service();
        var raw = Decompress(Fixture);
        HttpContent content = how switch
        {
            "gzip-body" => new ByteArrayContent(Fixture),
            "raw" => new ByteArrayContent(raw),
            "content-encoding" => Gzip(raw),
            _ => new MultipartFormDataContent { { new ByteArrayContent(Fixture), "profile", "cpu.pb.gz" } },
        };

        var response = await factory.CreateClient().PostAsync($"/ingest/pprof?service={service}&time=2026-12-03T12:00:00Z&duration=15", content, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(130_000_000, await TotalAsync(service));
        var types = await _client.GetFromJsonAsync<JsonElement>($"/api/profiles/types?from={Iso(T0)}&to={Iso(T0.AddSeconds(1))}", Ct);
        Assert.Equal(
            ["cpu:nanoseconds", "samples:count"],
            types.GetProperty("types").EnumerateArray().Where(t => t.GetProperty("service").GetString() == service)
                .Select(t => $"{t.GetProperty("type").GetString()}:{t.GetProperty("unit").GetString()}"));
    }

    [Theory]
    [InlineData("", "not a profile", "application/octet-stream", HttpStatusCode.BadRequest)]
    [InlineData("time=yesterday", "", "application/octet-stream", HttpStatusCode.BadRequest)]
    [InlineData("duration=-1", "", "application/octet-stream", HttpStatusCode.BadRequest)]
    [InlineData("", "br", "application/octet-stream", HttpStatusCode.UnsupportedMediaType)]
    public async Task A_bad_pprof_upload_is_refused(string query, string body, string contentType, HttpStatusCode status)
    {
        var content = new ByteArrayContent(body == "br" ? Fixture : System.Text.Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        if (body == "br")
        {
            content.Headers.ContentEncoding.Add("br");
        }

        var response = await factory.CreateClient().PostAsync($"/ingest/pprof?service=bad&{query}", content, Ct);

        Assert.Equal(status, response.StatusCode);
    }

    [Fact]
    public async Task Otlp_profiles_store_their_samples_and_report_rejected_profiles()
    {
        var service = Service();
        var request = Request(service);
        var broken = request.ResourceProfiles[0].ScopeProfiles[0].Profiles[0].Clone();
        broken.Samples[0].StackIndex = 42;
        request.ResourceProfiles[0].ScopeProfiles[0].Profiles.Add(broken);

        var response = await factory.CreateClient().PostAsync("/v1development/profiles", Protobuf(request), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var export = ExportProfilesServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(1, export.PartialSuccess.RejectedProfiles);
        Assert.Contains("stack_index", export.PartialSuccess.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(150, await TotalAsync(service));
    }

    [Fact]
    public async Task Profile_reads_need_a_user_and_unknown_profile_paths_are_404()
    {
        var query = "/api/profiles/flamegraph?type=cpu:nanoseconds";
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync(query, Ct)).StatusCode);
        var viewer = factory.CreateAuthenticatedClient(Role.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(query, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/profiles/types", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.CreateClient().PostAsync("/v1development/profile", Protobuf(new ExportProfilesServiceRequest()), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.CreateClient().GetAsync("/v1development/anything", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_series_step_is_widened_to_at_most_a_thousand_buckets()
    {
        var series = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/profiles/series?type=cpu:nanoseconds&from={Iso(T0.AddDays(-1))}&to={Iso(T0)}&step=1", Ct);
        Assert.Equal(300, series.GetProperty("step").GetInt64());

        var auto = await _client.GetFromJsonAsync<JsonElement>($"/api/profiles/series?type=cpu:nanoseconds&from={Iso(T0.AddHours(-1))}&to={Iso(T0)}", Ct);
        Assert.Equal(60, auto.GetProperty("step").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/profiles/series?type=cpu:nanoseconds&step=0", Ct)).StatusCode);
    }

    private async Task<long> TotalAsync(string service)
    {
        var graph = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/profiles/flamegraph?type=cpu:nanoseconds&service={service}&from={Iso(T0.AddHours(-1))}&to={Iso(T0.AddHours(1))}", Ct);
        return graph.GetProperty("total").GetInt64();
    }

    private static string Service() => "s" + Guid.NewGuid().ToString("N")[..12];

    private static string Iso(DateTimeOffset at) => Uri.EscapeDataString(at.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    private static byte[] Decompress(byte[] gzipped)
    {
        using var input = new GZipStream(new MemoryStream(gzipped), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static ByteArrayContent Gzip(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw);
        }

        var content = new ByteArrayContent(output.ToArray());
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    internal static ByteArrayContent Protobuf(IMessage request)
    {
        var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.ContentType = new("application/x-protobuf");
        return content;
    }

    /// <summary>A cpu profile of <paramref name="service"/> at <see cref="T0"/>: main → work, 100 in a span of <see cref="TraceId"/> and 50 outside any.</summary>
    internal static ExportProfilesServiceRequest Request(string service)
    {
        var profile = new Profile
        {
            SampleType = new OpenTelemetry.Proto.Profiles.V1Development.ValueType { TypeStrindex = 1, UnitStrindex = 2 },
            TimeUnixNano = OtlpMetricTests.Nanos(T0),
            DurationNano = 10_000_000_000,
        };
        profile.Samples.Add(new Sample { StackIndex = 1, Values = { 100 }, LinkIndex = 1 });
        profile.Samples.Add(new Sample { StackIndex = 1, Values = { 30, 20 } });
        var dictionary = new ProfilesDictionary
        {
            StringTable = { "", "cpu", "nanoseconds", "main", "work" },
            FunctionTable = { new Function(), new Function { NameStrindex = 3 }, new Function { NameStrindex = 4 } },
            LocationTable =
            {
                new Location(),
                new Location { Lines = { new Line { FunctionIndex = 1 } } },
                new Location { Lines = { new Line { FunctionIndex = 2 } } },
            },
            StackTable = { new Stack(), new Stack { LocationIndices = { 2, 1 } } },
            LinkTable =
            {
                new Link(),
                new Link { TraceId = ByteString.CopyFrom(Convert.FromHexString(TraceId)), SpanId = ByteString.CopyFrom(Convert.FromHexString(SpanId)) },
            },
        };
        var resource = new ResourceProfiles
        {
            Resource = new Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = service } } } },
            ScopeProfiles = { new ScopeProfiles { Profiles = { profile } } },
        };
        return new ExportProfilesServiceRequest { ResourceProfiles = { resource }, Dictionary = dictionary };
    }
}
