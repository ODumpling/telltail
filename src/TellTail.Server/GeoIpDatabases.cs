using System.Net;
using MaxMind.Db;
using Microsoft.Extensions.Options;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// The GeoIP databases <c>geoip</c> processors look addresses up in (<see cref="GeoIpOptions"/>): MaxMind DB files, read
/// into memory (so the files aren't held open, and an update can replace them at any time). Each file is checked every
/// <see cref="GeoIpOptions.CheckInterval"/>; one whose time or size changed is loaded again and swapped in once it reads,
/// while lookups use the one loaded before. A file that is missing or doesn't read is logged (once per change) and the one
/// loaded before is kept. Lookups never throw: with no database loaded they find nothing (logged once).
/// </summary>
public sealed partial class GeoIpDatabases(IOptions<EnrichmentOptions> options, IServiceProvider services, ILogger<GeoIpDatabases> logger)
    : BackgroundService, IGeoIpLookup
{
    /// <summary>The longest ingest waits for the first load of the databases (they are used without it after that).</summary>
    private static readonly TimeSpan FirstLoadWait = TimeSpan.FromSeconds(10);

    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Database? _city;
    private Database? _asn;
    private int _warnedNone;
    private int _warnedLookup;

    /// <summary>One configured file: what is loaded from it now, and the file's state when it was last read.</summary>
    private sealed class Database(string name, string setting, string path)
    {
        public string Name { get; } = name;

        public string Setting { get; } = setting;

        public string Path { get; } = path;

        public volatile Reader? Reader;

        /// <summary>The file's time and size when last read (or found missing), so it is read again only once it changes.</summary>
        public (DateTime Written, long Length)? Stamp;

        /// <summary>Why the last read failed (null after one that worked).</summary>
        public volatile string? Error;

        /// <summary>Why the loaded file may not be the kind this setting is for (a city database set as the ASN one, ...), or null.</summary>
        public volatile string? Mismatch;

        /// <summary>Whether a file of this database type holds what this setting looks up (unknown types are taken as they are).</summary>
        public string? Check(string databaseType)
        {
            var asn = databaseType.Contains("ASN", StringComparison.OrdinalIgnoreCase) || databaseType.Contains("ISP", StringComparison.OrdinalIgnoreCase);
            var place = databaseType.Contains("City", StringComparison.OrdinalIgnoreCase) || databaseType.Contains("Country", StringComparison.OrdinalIgnoreCase);
            return Setting.EndsWith("AsnDatabase", StringComparison.Ordinal)
                ? place && !asn ? $"the {Name} database ({Setting}) is a {databaseType} database, not an ASN one: it finds no networks" : null
                : asn && !place ? $"the {Name} database ({Setting}) is a {databaseType} database, not a city or country one: it finds no locations" : null;
        }
    }

    /// <summary>Whether any database is configured.</summary>
    public bool Configured => Databases().Any();

    /// <summary>
    /// Why <c>geoip</c> processors may do less than asked on this node: no database configured, or one not loaded (null
    /// when every configured database is loaded).
    /// </summary>
    public string? Problem()
    {
        Init();
        var databases = Databases().ToList();
        if (databases.Count == 0)
        {
            return $"No GeoIP database is configured ({EnrichmentOptions.SectionName}:GeoIp:CityDatabase, {EnrichmentOptions.SectionName}:GeoIp:AsnDatabase): "
                + "this processor does nothing until one is.";
        }

        var mismatched = databases.Where(d => d.Reader is not null && d.Mismatch is not null).Select(d => d.Mismatch).ToList();
        var wrongKind = mismatched.Count == 0 ? null : $"On this server {string.Join("; ", mismatched)}. Set it as the other database.";
        var missing = databases.Where(d => d.Reader is null).ToList();
        if (missing.Count == 0)
        {
            return wrongKind;
        }

        var why = string.Join("; ", missing.Select(d => $"the {d.Name} database ({d.Setting}) isn't loaded: {d.Error ?? "not read yet"}"));
        var problem = missing.Count == databases.Count
            ? $"On this server {why}. This processor does nothing until it is."
            : $"On this server {why}. This processor stores what the other database knows.";
        return wrongKind is null ? problem : $"{problem} {wrongKind}";
    }

    /// <summary>Waits (a little) for the first load of the databases, so the first events after startup are enriched.</summary>
    public async ValueTask WhenLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loaded.Task.IsCompleted || !Configured)
        {
            return;
        }

        try
        {
            await _loaded.Task.WaitAsync(FirstLoadWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            // Still loading (a large file on a slow disk): these events go without; later ones get it.
        }
    }

    public GeoIpResult? Find(IPAddress address)
    {
        Init();
        var city = _city?.Reader;
        var asn = _asn?.Reader;
        if (city is null && asn is null)
        {
            if (Interlocked.Exchange(ref _warnedNone, 1) == 0)
            {
                LogNoDatabase();
            }

            return null;
        }

        try
        {
            var place = city?.Find<CityRecord>(address);
            var network = asn?.Find<AsnRecord>(address);
            if (place is null && network is null)
            {
                return null;
            }

            var region = place?.Subdivisions is [var first, ..] ? first : null;
            return new GeoIpResult(
                place?.Country?.IsoCode,
                place?.Country?.Name,
                region?.IsoCode,
                region?.Name,
                place?.City?.Name,
                place?.Location?.Latitude,
                place?.Location?.Longitude,
                network?.Number,
                network?.Organization);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An IPv6 address in an IPv4-only database, or a damaged database: nothing found, logged once.
            if (Interlocked.Exchange(ref _warnedLookup, 1) == 0)
            {
                LogLookupFailed(ex.GetType().Name);
            }

            return null;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Init();
        if (!Configured)
        {
            _loaded.TrySetResult();
            return;
        }

        var interval = options.Value.GeoIp.CheckInterval;
        if (interval < TimeSpan.FromSeconds(1) || interval > TimeSpan.FromDays(1))
        {
            interval = new GeoIpOptions().CheckInterval;
        }

        var time = services.GetRequiredService<TimeProvider>();
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            Check();
            _loaded.TrySetResult();
            try
            {
                await Task.Delay(interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Reads each configured file that changed since it was last read (also what the periodic check runs).</summary>
    internal void Check()
    {
        Init();
        foreach (var database in Databases())
        {
            Load(database);
        }

        // A database loaded: a later lack of one is logged again.
        if (_city?.Reader is not null || _asn?.Reader is not null)
        {
            Volatile.Write(ref _warnedNone, 0);
        }
    }

    private void Load(Database database)
    {
        (DateTime, long)? stamp;
        try
        {
            var file = new FileInfo(database.Path);
            stamp = file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stamp = null;
        }

        if (stamp is null)
        {
            if (database.Error is null || database.Stamp is not null)
            {
                database.Stamp = null;
                database.Error = "the file isn't there";
                LogMissing(database.Name, database.Path);
            }

            return;
        }

        if (database.Stamp == stamp && (database.Reader is not null || database.Error is not null))
        {
            return;
        }

        database.Stamp = stamp;
        try
        {
            // Read into memory: the file isn't held open, so an update can replace (or rewrite) it at any time.
            var reader = new Reader(database.Path, FileAccessMode.Memory);
            database.Mismatch = database.Check(reader.Metadata.DatabaseType);
            database.Reader = reader;
            database.Error = null;
            LogLoaded(database.Name, database.Path, reader.Metadata.DatabaseType, reader.Metadata.BuildDate);
            if (database.Mismatch is { } mismatch)
            {
                LogWrongKind(mismatch);
            }

            // A failed lookup on the database loaded before is logged again for this one.
            Volatile.Write(ref _warnedLookup, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDatabaseException or DeserializationException or ArgumentException)
        {
            // Half written (an update in progress), or not a MaxMind DB file: the one loaded before is kept.
            database.Error = ex is IOException or UnauthorizedAccessException ? "the file can't be read" : "it isn't a MaxMind DB (.mmdb) file";
            LogUnreadable(database.Name, database.Path, ex.GetType().Name, database.Reader is not null);
        }
    }

    private IEnumerable<Database> Databases()
    {
        Init();
        return new[] { _city, _asn }.OfType<Database>();
    }

    private void Init()
    {
        if (Volatile.Read(ref _initialized) != 0)
        {
            return;
        }

        lock (_loaded)
        {
            if (_initialized != 0)
            {
                return;
            }

            var settings = options.Value.GeoIp;
            var data = EventStorage.ResolveDataPath(services);
            _city = Create("city", "CityDatabase", settings.CityDatabase);
            _asn = Create("ASN", "AsnDatabase", settings.AsnDatabase);
            Volatile.Write(ref _initialized, 1);

            Database? Create(string name, string key, string path) => string.IsNullOrWhiteSpace(path)
                ? null
                : new Database(name, $"{EnrichmentOptions.SectionName}:GeoIp:{key}", Path.GetFullPath(path.Trim(), data));
        }
    }

    private int _initialized;

    [LoggerMessage(LogLevel.Information, "Loaded the GeoIP {Name} database {Path} ({DatabaseType}, built {BuildDate:yyyy-MM-dd})")]
    private partial void LogLoaded(string name, string path, string databaseType, DateTime buildDate);

    [LoggerMessage(LogLevel.Warning, "GeoIP: {Mismatch}; set it as the other database")]
    private partial void LogWrongKind(string mismatch);

    [LoggerMessage(LogLevel.Warning, "The GeoIP {Name} database {Path} isn't there; geoip processors use what else is loaded")]
    private partial void LogMissing(string name, string path);

    [LoggerMessage(LogLevel.Warning, "The GeoIP {Name} database {Path} can't be read ({ExceptionType}); kept the one loaded before: {KeptPrevious}")]
    private partial void LogUnreadable(string name, string path, string exceptionType, bool keptPrevious);

    [LoggerMessage(LogLevel.Warning, "A geoip processor ran, but no GeoIP database is loaded (see Enrichment:GeoIp); it does nothing until one is")]
    private partial void LogNoDatabase();

    [LoggerMessage(LogLevel.Warning, "A GeoIP lookup failed ({ExceptionType}): an IPv6 address in an IPv4-only database, or a damaged database; such lookups find nothing")]
    private partial void LogLookupFailed(string exceptionType);

    // The parts of a City (or Country) and an ASN database record geoip processors store, as GeoLite2 and DB-IP Lite name them.

    internal sealed class CityRecord
    {
        [Constructor]
        public CityRecord(
            [MapKey("country")] Place? country = null,
            [MapKey("subdivisions")] List<Place>? subdivisions = null,
            [MapKey("city")] Place? city = null,
            [MapKey("location")] Location? location = null)
        {
            Country = country;
            Subdivisions = subdivisions;
            City = city;
            Location = location;
        }

        public Place? Country { get; }

        public List<Place>? Subdivisions { get; }

        public Place? City { get; }

        public Location? Location { get; }
    }

    internal sealed class Place
    {
        [Constructor]
        public Place([MapKey("iso_code")] string? isoCode = null, [MapKey("names")] Dictionary<string, string>? names = null)
        {
            IsoCode = isoCode;
            Name = names?.GetValueOrDefault("en");
        }

        public string? IsoCode { get; }

        /// <summary>The English name.</summary>
        public string? Name { get; }
    }

    internal sealed class Location
    {
        [Constructor]
        public Location([MapKey("latitude")] double? latitude = null, [MapKey("longitude")] double? longitude = null)
        {
            Latitude = latitude;
            Longitude = longitude;
        }

        public double? Latitude { get; }

        public double? Longitude { get; }
    }

    internal sealed class AsnRecord
    {
        [Constructor]
        public AsnRecord(
            [MapKey("autonomous_system_number")] long? number = null,
            [MapKey("autonomous_system_organization")] string? organization = null)
        {
            Number = number;
            Organization = organization;
        }

        public long? Number { get; }

        public string? Organization { get; }
    }
}
