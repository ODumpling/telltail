using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Plugins;
using TellTail.Plugins;

namespace TellTail.Server;

/// <summary>
/// Plugins (Admins: plugins run code on the host): <c>/api/plugins</c> lists the installed plugins (discovered again on
/// each call) and the folders that couldn't be loaded; <c>/api/plugins/instances</c> manages instances. Values of
/// <c>secret</c> settings are write-only: responses name the secrets that are set, an update that leaves one out (or
/// null) keeps it and an empty one removes it. Each instance's status is this node's (<see cref="PluginSupervisor"/>).
/// Editors, who set up alert channels, list the notifier instances by name at <c>/api/plugins/notifiers</c>.
/// </summary>
public static class PluginEndpoints
{
    /// <summary>Most instances a server has: each is a process on every node that runs it.</summary>
    public const int MaxInstances = 50;

    public static RouteGroupBuilder MapPluginEndpoints(this RouteGroupBuilder api)
    {
        var plugins = api.MapGroup("/plugins").RequireAuthorization(UserAuthentication.AdminPolicy);
        plugins.MapGet("", ListPlugins).WithName("ListPlugins");
        plugins.MapGet("/instances", ListInstances).WithName("ListPluginInstances");
        plugins.MapPost("/instances", Create).WithName("CreatePluginInstance");
        plugins.MapPut("/instances/{id:int}", Update).WithName("UpdatePluginInstance");
        plugins.MapDelete("/instances/{id:int}", Delete).WithName("DeletePluginInstance");
        plugins.MapPost("/instances/{id:int}/restart", Restart).WithName("RestartPluginInstance");

        // Editors set up alert channels: they choose among the notifier instances (names only).
        api.MapGet("/plugins/notifiers", ListNotifiers).WithName("ListPluginNotifiers").RequireAuthorization(UserAuthentication.EditorPolicy).WithDataAccess(DataAccess.None);
        return api;
    }

    private static IResult ListPlugins(PluginCatalog catalog, PluginSupervisor supervisor, [FromServices] TenantContext? tenant)
    {
        var scan = catalog.Scan();
        return TypedResults.Ok(new PluginsDto(
            supervisor.Enabled,
            tenant.Shown(catalog.Root),
            [.. scan.Plugins.OrderBy(p => p.Manifest.Name, StringComparer.OrdinalIgnoreCase).Select(p => ToDto(p.Manifest, Path.GetFileName(p.Folder)))],
            [.. scan.Errors.Select(e => tenant is null
                ? new PluginErrorDto(e.Folder, e.Error)
                : new PluginErrorDto(Path.GetFileName(e.Folder), e.Error.Replace(catalog.Root, "plugins", StringComparison.Ordinal)))]));
    }

    private static async Task<IResult> ListNotifiers(MetadataDbContext db, PluginCatalog catalog, CancellationToken cancellationToken)
    {
        var scan = catalog.Current.Plugins.Count == 0 ? catalog.Scan() : catalog.Current;
        var notifiers = (await db.PluginInstances.AsNoTracking().ToListAsync(cancellationToken))
            .Select(i => (Instance: i, Manifest: scan.Find(i.PluginId)?.Manifest))
            .Where(x => x.Manifest is null || x.Manifest.Capabilities.Contains(PluginProtocol.NotifierCapability))
            .OrderBy(x => x.Instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => new NotifierDto(x.Instance.Id, x.Instance.Name, x.Manifest?.Name, x.Instance.Enabled))
            .ToList();
        return TypedResults.Ok(notifiers);
    }

    private static async Task<IResult> ListInstances(MetadataDbContext db, PluginCatalog catalog, PluginSupervisor supervisor, CancellationToken cancellationToken)
    {
        var scan = catalog.Current.Plugins.Count == 0 ? catalog.Scan() : catalog.Current;
        var status = supervisor.Status();
        var usage = await UsageAsync(db, null, cancellationToken);
        var instances = (await db.PluginInstances.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => ToDto(i, scan.Find(i.PluginId)?.Manifest, status.GetValueOrDefault(i.Id), usage.GetValueOrDefault(i.Id)))
            .ToList();
        return TypedResults.Ok(new InstancesDto(supervisor.Enabled, supervisor.IsLeader, instances));
    }

    private static async Task<IResult> Create(
        InstanceInput request, MetadataDbContext db, PluginCatalog catalog, PluginSupervisor supervisor, IAuditLog audit, TimeProvider time,
        CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.PluginInstances.CountAsync(cancellationToken) >= MaxInstances)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: $"There can be at most {MaxInstances} plugin instances.");
        }

        var now = time.GetUtcNow();
        var instance = new PluginInstance { Name = "", PluginId = request.PluginId?.Trim() ?? "", CreatedAt = now, UpdatedAt = now };
        var (manifest, errors) = await ApplyAsync(request, instance, db, catalog, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        db.PluginInstances.Add(instance);
        if (!await TrySaveAsync(db, cancellationToken))
        {
            return Invalid(NameTaken());
        }

        var secrets = manifest!.Settings.Count(f => f.Type == PluginSettingTypes.Secret && PluginInstanceSettings.Parse(instance.Settings)[f.Name] is not null);
        var details = $"Plugin: {instance.PluginId}{(secrets > 0 ? $", {secrets} secret{(secrets == 1 ? "" : "s")} set" : "")}{(instance.Enabled ? "" : ", disabled")}";
        await audit.RecordAsync(AuditActions.PluginInstanceCreate, Target(instance), details, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(supervisor, cancellationToken);
        return TypedResults.Created(
            $"/api/plugins/instances/{instance.Id}",
            ToDto(instance, manifest, supervisor.Status().GetValueOrDefault(instance.Id), null));
    }

    private static async Task<IResult> Update(
        int id, InstanceInput request, MetadataDbContext db, PluginCatalog catalog, PluginSupervisor supervisor, IAuditLog audit, TimeProvider time,
        CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.PluginInstances.FindAsync([id], cancellationToken) is not { } instance)
        {
            return TypedResults.NotFound();
        }

        var (name, enabled, settings) = (instance.Name, instance.Enabled, instance.Settings);
        var (manifest, errors) = await ApplyAsync(request, instance, db, catalog, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        instance.UpdatedAt = time.GetUtcNow();
        instance.Version++;
        if (!await TrySaveAsync(db, cancellationToken))
        {
            return Invalid(NameTaken());
        }

        var changed = new List<string>();
        if (name != instance.Name)
        {
            changed.Add("name");
        }

        if (PluginInstanceSettings.Changed(settings, instance.Settings) is { Count: > 0 } settingNames)
        {
            changed.Add($"settings ({string.Join(", ", settingNames)})");
        }

        var parts = new List<string>();
        if (changed.Count > 0)
        {
            parts.Add($"Changed {string.Join(", ", changed)}");
        }

        if (enabled != instance.Enabled)
        {
            parts.Add(instance.Enabled ? "Enabled" : "Disabled");
        }

        await audit.RecordAsync(
            AuditActions.PluginInstanceUpdate, Target(instance), parts.Count == 0 ? "No change" : string.Join("; ", parts), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(supervisor, cancellationToken);
        var usage = await UsageAsync(db, id, cancellationToken);
        return TypedResults.Ok(ToDto(instance, manifest, supervisor.Status().GetValueOrDefault(instance.Id), usage.GetValueOrDefault(id)));
    }

    /// <summary>Deletes the instance (its processes stop on every node); 409 while forwarding outputs or alert channels use it.</summary>
    private static async Task<IResult> Delete(int id, MetadataDbContext db, PluginSupervisor supervisor, IAuditLog audit, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.PluginInstances.FindAsync([id], cancellationToken) is not { } instance)
        {
            return TypedResults.NotFound();
        }

        if ((await UsageAsync(db, id, cancellationToken)).GetValueOrDefault(id) is { } used)
        {
            return InUse(used);
        }

        db.PluginInstances.Remove(instance);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // An output or channel picked it up meanwhile.
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Forwarding outputs or alert channels use this instance. Remove it from them first.");
        }

        await audit.RecordAsync(AuditActions.PluginInstanceDelete, Target(instance), $"Plugin: {instance.PluginId}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(supervisor, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>Restarts the instance's process on every node (a new version), clearing a <c>failed</c> state.</summary>
    private static async Task<IResult> Restart(int id, MetadataDbContext db, PluginSupervisor supervisor, IAuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.PluginInstances.FindAsync([id], cancellationToken) is not { } instance)
        {
            return TypedResults.NotFound();
        }

        instance.Version++;
        instance.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.PluginInstanceRestart, Target(instance), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ReloadAsync(supervisor, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>Validates <paramref name="input"/> into <paramref name="instance"/>: the plugin's manifest, or the field errors.</summary>
    private static async Task<(PluginManifest? Manifest, Dictionary<string, string[]>? Errors)> ApplyAsync(
        InstanceInput input, PluginInstance instance, MetadataDbContext db, PluginCatalog catalog, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var name = input.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > PluginInstance.MaxNameLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Enter a name of 1–{PluginInstance.MaxNameLength} characters."];
        }
        else if ((await db.PluginInstances.Where(i => i.Id != instance.Id).Select(i => i.Name).ToListAsync(cancellationToken))
            .Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            errors["name"] = NameTaken()["name"];
        }

        var pluginId = input.PluginId?.Trim();
        if (instance.Id != 0 && pluginId is not null && pluginId != instance.PluginId)
        {
            errors["pluginId"] = ["An instance's plugin can't change; create a new instance."];
            return (null, errors);
        }

        var manifest = catalog.Scan().Find(instance.PluginId)?.Manifest;
        if (manifest is null && instance.Id != 0)
        {
            // Removed (from this node) since: it can still be renamed, disabled or enabled, its settings kept as they are
            // (they can't be checked without the manifest).
            if (input.Settings is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
            {
                errors["settings"] = [$"The plugin {instance.PluginId} isn't installed (on this node): its settings can't be changed. Leave them out to keep them."];
            }

            if (errors.Count > 0)
            {
                return (null, errors);
            }

            instance.Name = name;
            instance.Enabled = input.Enabled ?? instance.Enabled;
            return (null, null);
        }

        if (manifest is null)
        {
            errors["pluginId"] = [instance.PluginId.Length == 0 ? "Choose a plugin." : $"The plugin {instance.PluginId} isn't installed (on this node)."];
            return (null, errors);
        }

        var saved = PluginInstanceSettings.Parse(instance.Settings);
        if (instance.Id != 0 && input.Settings is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            // Left out: kept as saved (as for a plugin that isn't installed: a node without it sends none), but they must
            // still suit the manifest (an upgrade may have made a setting required).
            PluginInstanceSettings.Validate(manifest, PluginInstanceSettings.AsInput(manifest, saved), saved, errors);
            if (errors.Count > 0)
            {
                return (manifest, errors);
            }

            instance.Name = name;
            instance.Enabled = input.Enabled ?? instance.Enabled;
            return (manifest, null);
        }

        var settings = PluginInstanceSettings.Validate(manifest, input.Settings, saved, errors);
        var json = settings is null ? null : PluginInstanceSettings.Serialize(settings);
        if (json is not null && PluginInstanceSettings.Utf8Length(json) > PluginInstance.MaxSettingsLength)
        {
            errors["settings"] = [$"The settings are larger than {PluginInstance.MaxSettingsLength / 1024} KiB."];
        }

        if (errors.Count > 0)
        {
            return (manifest, errors);
        }

        instance.Name = name;
        instance.Settings = json!;
        instance.Enabled = input.Enabled ?? instance.Enabled;
        return (manifest, null);
    }

    /// <summary>The forwarding outputs and alert channels using each instance (or the one given).</summary>
    private static async Task<Dictionary<int, UsageDto>> UsageAsync(MetadataDbContext db, int? id, CancellationToken cancellationToken)
    {
        var outputs = await db.ForwardingOutputs.AsNoTracking()
            .Where(o => o.PluginInstanceId != null && (id == null || o.PluginInstanceId == id))
            .Select(o => new { Id = o.PluginInstanceId!.Value, o.Name })
            .ToListAsync(cancellationToken);
        var channels = await db.NotificationChannels.AsNoTracking()
            .Where(c => c.PluginInstanceId != null && (id == null || c.PluginInstanceId == id))
            .Select(c => new { Id = c.PluginInstanceId!.Value, c.Name })
            .ToListAsync(cancellationToken);
        return outputs.Select(o => o.Id).Union(channels.Select(c => c.Id)).ToDictionary(
            i => i,
            i => new UsageDto(
                [.. outputs.Where(o => o.Id == i).Select(o => o.Name).Order(StringComparer.OrdinalIgnoreCase)],
                [.. channels.Where(c => c.Id == i).Select(c => c.Name).Order(StringComparer.OrdinalIgnoreCase)]));
    }

    private static IResult InUse(UsageDto used)
    {
        var names = used.Outputs.Select(o => $"output {o}").Concat(used.Channels.Select(c => $"channel {c}"));
        return TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: $"In use by {string.Join(", ", names)}. Remove it from them first.");
    }

    private static async Task<bool> TrySaveAsync(MetadataDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // The unique name, taken meanwhile.
            return false;
        }
    }

    private static async Task ReloadAsync(PluginSupervisor supervisor, CancellationToken cancellationToken)
    {
        try
        {
            await supervisor.ReloadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Saved: the next refresh picks it up (and logs why this one failed).
            supervisor.Invalidate();
        }
    }

    private static Dictionary<string, string[]> NameTaken() => new() { ["name"] = ["Another instance has this name."] };

    private static IResult Invalid(IReadOnlyDictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, title: "Invalid plugin instance");

    private static AuditTarget Target(PluginInstance instance) =>
        new(AuditTargets.PluginInstance, instance.Id.ToString(CultureInfo.InvariantCulture), instance.Name);

    private static PluginDto ToDto(PluginManifest manifest, string folder) => new(
        manifest.Id,
        manifest.Name,
        manifest.Version,
        manifest.Description,
        manifest.Capabilities,
        [.. manifest.Settings.Select(f => new PluginSettingDto(
            f.Name, f.Label, f.Type, f.Required, f.Default is { } d ? JsonNode.Parse(d.GetRawText()) : null,
            [.. f.Options.Select(o => new PluginOptionDto(o.Value, o.Label))], f.Help))],
        folder);

    private static InstanceDto ToDto(PluginInstance instance, PluginManifest? manifest, PluginInstanceStatus? status, UsageDto? usage)
    {
        var (values, secrets) = PluginInstanceSettings.Shown(manifest, instance.Settings);
        return new InstanceDto(
            instance.Id,
            instance.Name,
            instance.PluginId,
            manifest?.Name,
            manifest?.Capabilities ?? [],
            instance.Enabled,
            values,
            secrets,
            instance.Version,
            instance.CreatedAt,
            instance.UpdatedAt,
            usage ?? new UsageDto([], []),
            status);
    }

    /// <param name="Enabled">Whether this node runs plugins (<c>Plugins:Enabled</c>).</param>
    /// <param name="Path">The folder plugins are installed in, on this node.</param>
    /// <param name="Errors">Folders that couldn't be loaded, and why.</param>
    /// <param name="Path">The plugins folder; null in a tenant, whose Admins don't install plugins.</param>
    public sealed record PluginsDto(bool Enabled, string? Path, IReadOnlyList<PluginDto> Plugins, IReadOnlyList<PluginErrorDto> Errors);

    /// <param name="Folder">The plugin's folder name under the plugins folder.</param>
    public sealed record PluginDto(
        string Id, string Name, string Version, string? Description, IReadOnlyList<string> Capabilities, IReadOnlyList<PluginSettingDto> Settings, string Folder);

    /// <param name="Type"><c>string</c>, <c>secret</c>, <c>number</c>, <c>boolean</c> or <c>select</c>.</param>
    public sealed record PluginSettingDto(
        string Name, string Label, string Type, bool Required, JsonNode? Default, IReadOnlyList<PluginOptionDto> Options, string? Help);

    public sealed record PluginOptionDto(string Value, string Label);

    public sealed record PluginErrorDto(string Folder, string Error);

    /// <param name="Leader">Whether this node runs inputs (it leads the cluster; always with one node).</param>
    public sealed record InstancesDto(bool Enabled, bool Leader, IReadOnlyList<InstanceDto> Instances);

    /// <param name="PluginName">The plugin's name; null when it isn't installed (on this node).</param>
    /// <param name="Settings">The saved settings, without secrets.</param>
    /// <param name="SecretsSet">Names of the secret settings that have a value (never returned).</param>
    /// <param name="Status">This node's process; null when this node doesn't run plugins.</param>
    public sealed record InstanceDto(
        int Id,
        string Name,
        string PluginId,
        string? PluginName,
        IReadOnlyList<string> Capabilities,
        bool Enabled,
        JsonObject Settings,
        IReadOnlyList<string> SecretsSet,
        int Version,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        UsageDto UsedBy,
        PluginInstanceStatus? Status);

    /// <param name="PluginName">The plugin's name; null when it isn't installed (on this node).</param>
    public sealed record NotifierDto(int Id, string Name, string? PluginName, bool Enabled);

    /// <param name="Outputs">Names of the forwarding outputs that send to it.</param>
    /// <param name="Channels">Names of the alert channels that deliver through it.</param>
    public sealed record UsageDto(IReadOnlyList<string> Outputs, IReadOnlyList<string> Channels);

    /// <param name="PluginId">The installed plugin's manifest id; can't change once created.</param>
    /// <param name="Settings">Name → value. A secret left out or null keeps its value, an empty one removes it; any other setting left out is unset (its default applies). Leave it out for an instance whose plugin isn't installed: its settings are kept.</param>
    /// <param name="Enabled">Null: enabled for a new instance, unchanged for an update.</param>
    public sealed record InstanceInput(string? Name, string? PluginId, JsonElement? Settings, bool? Enabled);
}
