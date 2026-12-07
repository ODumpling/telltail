namespace TellTail.Server;

/// <summary>Enrichment settings for parsing pipelines, bound from the <c>Enrichment</c> configuration section.</summary>
public sealed class EnrichmentOptions
{
    public const string SectionName = "Enrichment";

    /// <summary>The databases <c>geoip</c> processors look addresses up in.</summary>
    public GeoIpOptions GeoIp { get; set; } = new();
}

/// <summary>GeoIP databases: MaxMind DB (<c>.mmdb</c>) files, such as GeoLite2 or DB-IP Lite. None is bundled.</summary>
public sealed class GeoIpOptions
{
    /// <summary>
    /// A City (or Country) database: country, region, city and location. Relative to the data folder (or absolute); empty:
    /// none.
    /// </summary>
    public string CityDatabase { get; set; } = "";

    /// <summary>An ASN database: the network's autonomous system number and organization. Relative to the data folder (or absolute); empty: none.</summary>
    public string AsnDatabase { get; set; } = "";

    /// <summary>How often the files are checked for changes (a file replaced by an update is loaded again); 1 second to 1 day.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(1);
}
