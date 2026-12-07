using TellTail.Core.Pipelines;

namespace TellTail.Ingest.Pipelines;

/// <summary>Looks the field's IP address up in the GeoIP databases; stores what they know as an object in the target.</summary>
internal sealed class GeoIpStep(string field, string target, PipelineServices services) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text))
        {
            return null;
        }

        if (!IpAddresses.TryParse(text, out var address))
        {
            return "not an IP address";
        }

        // Private, loopback and reserved addresses have no location, and no database is asked about them.
        if (!IpAddresses.IsPublic(address) || services.GeoIp?.Find(address) is not { IsEmpty: false } found)
        {
            return null;
        }

        e.SetAttribute(target, found.ToJson());
        applied = true;
        return null;
    }
}

/// <summary>Parses the field as a user agent; stores the browser, OS and device as an object in the target.</summary>
internal sealed class UserAgentStep(string field, string target, PipelineServices services) : ProcessorStep
{
    /// <summary>How much of a user agent string is parsed: real ones are far shorter, and parsing costs time per character.</summary>
    public const int MaxLength = 1024;

    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var text) || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.Length > MaxLength)
        {
            text = text[..MaxLength];
        }

        if (services.UserAgents?.Parse(text) is not { IsEmpty: false } info)
        {
            return null;
        }

        e.SetAttribute(target, info.Json);
        applied = true;
        return null;
    }
}

/// <summary>Looks the field's value up in a lookup table; the matching row's columns become attributes.</summary>
internal sealed class LookupStep(
    string field, string table, string keyColumn, string[] columns, string prefix, bool ignoreCase, PipelineServices services) : ProcessorStep
{
    public override string? Apply(PipelineEvent e, out bool applied)
    {
        applied = false;
        if (!e.TryGetText(field, out var key) || services.LookupTables?.Find(table) is not { } data)
        {
            return null;
        }

        // A column the table no longer has (it was replaced) is skipped: the table's owner was told when replacing it.
        var keyIndex = data.ColumnIndex(keyColumn);
        var row = keyIndex < 0 ? -1 : data.Find(keyIndex, key, ignoreCase);
        if (row == LookupTableData.NotIndexed)
        {
            // Never built here, on the ingest path: the source builds it in the background, and this event goes without.
            services.LookupTables!.NotIndexed(table, keyColumn, ignoreCase);
            return null;
        }

        if (row < 0)
        {
            return null;
        }

        // Only the copied cells are read out of the row.
        Span<int> wanted = stackalloc int[LookupTables.MaxColumns];
        var count = 0;
        if (columns.Length == 0)
        {
            for (var i = 0; i < data.Columns.Count; i++)
            {
                if (i != keyIndex)
                {
                    wanted[count++] = i;
                }
            }
        }
        else
        {
            foreach (var column in columns)
            {
                if (data.ColumnIndex(column) is var i and >= 0 && count < wanted.Length)
                {
                    wanted[count++] = i;
                }
            }
        }

        var values = new string[count];
        data.Read(row, wanted[..count], values);
        for (var i = 0; i < count; i++)
        {
            Set(e, data.Columns[wanted[i]], values[i]);
        }

        applied = true;
        return null;
    }

    private void Set(PipelineEvent e, string column, string value)
    {
        if (value.Length > 0)
        {
            e.SetAttribute(prefix + column, PipelineValues.String(value));
        }
    }
}
