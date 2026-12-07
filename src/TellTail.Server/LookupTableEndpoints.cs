using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using TellTail.Core.Pipelines;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.LookupTables;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// Lookup tables (Admins, as parsing pipelines are): CSV files that <c>lookup</c> processors look values up in, at
/// <c>/api/lookup-tables</c>. <c>PUT /api/lookup-tables/{name}</c> uploads one (adds it, or replaces the one of that name)
/// as the request body or as the multipart file <c>file</c>; <c>GET .../{name}/csv</c> downloads it. A table a pipeline
/// uses can't be deleted, or replaced by one without the columns its processors name (409, naming the pipelines). Every
/// node picks changes up within <see cref="LookupTableCache.RefreshInterval"/> (this one at once). The audit log records a
/// table's shape (columns, rows, size), never its contents.
/// </summary>
public static class LookupTableEndpoints
{
    /// <summary>How many rows <c>GET /api/lookup-tables/{name}</c> returns as a preview.</summary>
    public const int PreviewRows = 20;

    public static RouteGroupBuilder MapLookupTableEndpoints(this RouteGroupBuilder api)
    {
        var tables = api.MapGroup("/lookup-tables").RequireAuthorization(UserAuthentication.AdminPolicy);
        tables.MapGet("", List).WithName("ListLookupTables");
        tables.MapGet("/{name}", Get).WithName("GetLookupTable");
        tables.MapGet("/{name}/csv", Download).WithName("DownloadLookupTable");
        tables.MapPut("/{name}", Save).WithName("SaveLookupTable");
        tables.MapDelete("/{name}", Delete).WithName("DeleteLookupTable");
        return api;
    }

    private static async Task<IResult> List(LookupTableService service, CancellationToken cancellationToken)
    {
        var uses = await service.UsesAsync(cancellationToken);
        return TypedResults.Ok((await service.ListAsync(cancellationToken)).Select(t => ToDto(t, uses)).ToList());
    }

    private static async Task<IResult> Get(string name, LookupTableService service, LookupTableCache cache, CancellationToken cancellationToken)
    {
        if (!LookupTables.IsValidName(name) || await service.FindInfoAsync(name, cancellationToken) is not { } info)
        {
            return TypedResults.NotFound();
        }

        // The table as held when a pipeline uses it; else only its first rows are read (checked when uploaded, so they
        // parse, or the cache has logged why not).
        IReadOnlyList<string[]> preview = [];
        if (cache.Get(name, info.Version) is { } held)
        {
            preview = held.FirstRows(PreviewRows);
        }
        else if (await service.FindAsync(name, cancellationToken) is { } table)
        {
            try
            {
                preview = LookupTableData.Preview(table.Content, PreviewRows);
            }
            catch (CsvException)
            {
                // Shown without rows.
            }
        }

        return TypedResults.Ok(ToDto(info, await service.UsesAsync(cancellationToken)) with { Preview = preview });
    }

    private static async Task<IResult> Download(string name, LookupTableService service, HttpContext http, CancellationToken cancellationToken)
    {
        if (!LookupTables.IsValidName(name) || await service.FindAsync(name, cancellationToken) is not { } table)
        {
            return TypedResults.NotFound();
        }

        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(Encoding.UTF8.GetBytes(table.Content), "text/csv; charset=utf-8", $"{table.Name}.csv");
    }

    /// <summary>Adds or replaces the table: 201 when added, 200 when replaced.</summary>
    private static async Task<IResult> Save(
        string name,
        HttpRequest request,
        LookupTableService service,
        LookupTableCache cache,
        MetadataDbContext db,
        IAuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!LookupTables.IsValidName(name))
        {
            return Invalid("name", $"A table name is 1–{LookupTables.MaxNameLength} lower-case letters, digits, _ and -, starting with a letter or digit.");
        }

        var (bytes, error) = await ReadAsync(request, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        string content;
        try
        {
            content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes!);
        }
        catch (DecoderFallbackException)
        {
            return Invalid("file", "The file must be UTF-8 text.");
        }

        if (content.StartsWith('﻿'))
        {
            content = content[1..];
        }

        LookupTableData data;
        try
        {
            data = LookupTableData.Parse(content);
        }
        catch (CsvException ex)
        {
            return Invalid("file", ex.Message);
        }

        // The change and its audit entry commit together; from the checks on, uploads, deletes and pipeline saves wait.
        await using var locked = await db.LockLookupTablesAsync(cancellationToken);
        var tables = await service.ListAsync(cancellationToken);
        var existing = tables.FirstOrDefault(t => t.Name == name);
        if (existing is null && tables.Count >= LookupTables.MaxTables)
        {
            return Conflict($"There can be at most {LookupTables.MaxTables} lookup tables.");
        }

        var size = Encoding.UTF8.GetByteCount(content);
        var total = tables.Where(t => t.Name != name).Sum(t => t.Bytes) + size;
        if (total > LookupTables.MaxTotalBytes)
        {
            return Conflict($"Lookup tables can be at most {Size(LookupTables.MaxTotalBytes)} together (each node holds them all in memory); this one would make {Size(total)}.");
        }

        if (existing is not null && Broken(name, data, await service.UsesAsync(cancellationToken)) is { } broken)
        {
            return Conflict(broken);
        }

        LookupTableInfo? before;
        try
        {
            before = await service.SaveAsync(name, data.Columns, data.RowCount, content, size, time.GetUtcNow(), cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Added meanwhile under the same name.
            return Conflict($"Table {name} was added meanwhile. Upload it again to replace it.");
        }

        var shape = Shape(data.Columns.Count, data.RowCount, size);
        await audit.RecordAsync(
            before is null ? AuditActions.LookupTableCreate : AuditActions.LookupTableUpdate,
            Target(name),
            before is null ? shape : $"{shape}; was {Shape(before.Columns.Count, before.Rows, before.Bytes)}",
            cancellationToken: cancellationToken);
        await locked.CommitAsync(cancellationToken);
        await RefreshAsync(cache, cancellationToken);

        var saved = (await service.ListAsync(cancellationToken)).Single(t => t.Name == name);
        var dto = ToDto(saved, await service.UsesAsync(cancellationToken));
        return before is null ? TypedResults.Created($"/api/lookup-tables/{name}", dto) : TypedResults.Ok(dto);
    }

    private static async Task<IResult> Delete(
        string name, LookupTableService service, LookupTableCache cache, MetadataDbContext db, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (!LookupTables.IsValidName(name))
        {
            return TypedResults.NotFound();
        }

        // The change and its audit entry commit together; from the in-use check on, pipeline saves wait.
        await using var locked = await db.LockLookupTablesAsync(cancellationToken);
        var uses = (await service.UsesAsync(cancellationToken)).Where(u => u.Table == name).Select(u => u.Use).ToList();
        if (uses.Count > 0 && (await service.ListAsync(cancellationToken)).Any(t => t.Name == name))
        {
            return Conflict($"Table {name} is used by {Describe(uses)}. Remove those processors first.");
        }

        if (await service.DeleteAsync(name, cancellationToken) is not { } deleted)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            AuditActions.LookupTableDelete, Target(name), Shape(deleted.Columns.Count, deleted.Rows, deleted.Bytes), cancellationToken: cancellationToken);
        await locked.CommitAsync(cancellationToken);
        await RefreshAsync(cache, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Brings this node's tables up to date after a change (a replaced table a pipeline uses is read and indexed now, on
    /// this request, rather than by ingest). Saved already: a store that fails now leaves it to the next refresh.
    /// </summary>
    private static async Task RefreshAsync(LookupTableCache cache, CancellationToken cancellationToken)
    {
        cache.Invalidate();
        await cache.RefreshAsync(CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// The request's file (the multipart file <c>file</c>, or the body), or the response refusing it: 413 over
    /// <see cref="LookupTables.MaxBytes"/>, 400 when there is none.
    /// </summary>
    private static async Task<(byte[]? Bytes, IResult? Error)> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var tooLarge = TypedResults.Problem(
            statusCode: StatusCodes.Status413PayloadTooLarge, title: $"A lookup table can be at most {Size(LookupTables.MaxBytes)}.");
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            // Room for a multipart envelope around the largest file.
            limit.MaxRequestBodySize = LookupTables.MaxBytes + (64 * 1024);
        }

        Stream stream;
        IFormCollection? form = null;
        if (request.HasFormContentType)
        {
            try
            {
                form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = LookupTables.MaxBytes }, cancellationToken);
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("body length limit", StringComparison.Ordinal))
            {
                return (null, tooLarge);
            }
            catch (InvalidDataException)
            {
                return (null, Invalid("file", "The form couldn't be read. Send the CSV file as 'file' (multipart/form-data), or as the request body."));
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return (null, tooLarge);
            }

            if (form.Files.GetFile("file") is not { Length: > 0 } file)
            {
                return (null, Invalid("file", "Choose a CSV file."));
            }

            if (file.Length > LookupTables.MaxBytes)
            {
                return (null, tooLarge);
            }

            stream = file.OpenReadStream();
        }
        else
        {
            stream = request.Body;
        }

        await using (stream)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    if (buffer.Length + read > LookupTables.MaxBytes)
                    {
                        return (null, tooLarge);
                    }

                    buffer.Write(chunk, 0, read);
                }
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return (null, tooLarge);
            }

            return buffer.Length == 0 ? (null, Invalid("file", "Send a CSV file: its first row names the columns.")) : (buffer.ToArray(), null);
        }
    }

    /// <summary>Why the processors using the table can't use <paramref name="data"/> instead (they name a column it doesn't have), or null.</summary>
    private static string? Broken(string name, LookupTableData data, IReadOnlyList<(string Table, LookupTableUse Use)> uses)
    {
        var broken = new List<string>();
        foreach (var (table, use) in uses)
        {
            if (table != name)
            {
                continue;
            }

            var missing = new[] { use.Processor.KeyColumn }.Concat(use.Processor.Columns).Select(c => c.Trim())
                .Where(c => data.ColumnIndex(c) < 0).Distinct(StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                broken.Add($"{Describe([use])} uses {string.Join(", ", missing)}");
            }
        }

        return broken.Count == 0
            ? null
            : $"The new file for {name} lacks columns that pipelines use: {string.Join("; ", broken)}. Change those processors first, or upload a file with those columns.";
    }

    private static string Describe(IEnumerable<LookupTableUse> uses) =>
        string.Join(", ", uses.Select(u => u.Key is null
            ? $"the global pipeline (processors[{u.Index}])"
            : $"API key {u.Key.Title}'s pipeline (processors[{u.Index}])"));

    private static LookupTableDto ToDto(LookupTableInfo table, IReadOnlyList<(string Table, LookupTableUse Use)> uses) => new(
        table.Name,
        table.Columns,
        table.Rows,
        table.Bytes,
        table.CreatedAt,
        table.UpdatedAt,
        [.. uses.Where(u => u.Table == table.Name).Select(u => new LookupTableUseDto(u.Use.Key?.Id, u.Use.Key?.Title, u.Use.Index))]);

    private static AuditTarget Target(string name) => new(AuditTargets.LookupTable, name, name);

    private static string Shape(int columns, int rows, long bytes) =>
        $"{columns} {(columns == 1 ? "column" : "columns")}, {rows.ToString("N0", CultureInfo.InvariantCulture)} {(rows == 1 ? "row" : "rows")}, {Size(bytes)}";

    private static string Size(long bytes) => bytes < 1024 * 1024
        ? $"{Math.Max(1, (bytes + 1023) / 1024).ToString(CultureInfo.InvariantCulture)} KiB"
        : $"{(bytes / (1024d * 1024)).ToString("0.#", CultureInfo.InvariantCulture)} MiB";

    private static IResult Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static IResult Conflict(string title) => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: title);

    /// <param name="UsedBy">The lookup processors that use the table: in the global pipeline (<c>keyId</c> null) or a key's.</param>
    /// <param name="Preview">Only from <c>GET /api/lookup-tables/{name}</c>: its first rows.</param>
    public sealed record LookupTableDto(
        string Name,
        IReadOnlyList<string> Columns,
        int Rows,
        long Bytes,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<LookupTableUseDto> UsedBy,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string[]>? Preview = null);

    /// <param name="Index">The processor's position in that pipeline.</param>
    public sealed record LookupTableUseDto(int? KeyId, string? KeyTitle, int Index);
}
