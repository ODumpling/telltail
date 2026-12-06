using System.Text.Json;
using System.Text.RegularExpressions;

namespace TellTail.Plugins;

/// <summary>Types of a plugin setting, as the manifest names them.</summary>
public static class PluginSettingTypes
{
    public const string String = "string";

    /// <summary>A string the API never returns once saved (a password, a token).</summary>
    public const string Secret = "secret";

    public const string Number = "number";
    public const string Boolean = "boolean";

    /// <summary>One of <see cref="PluginSettingField.Options"/>.</summary>
    public const string Select = "select";

    public static readonly IReadOnlyList<string> All = [String, Secret, Number, Boolean, Select];
}

/// <summary>One choice of a <see cref="PluginSettingTypes.Select"/> setting.</summary>
public sealed record PluginSettingOption(string Value, string Label);

/// <summary>A setting each instance of the plugin has; the server validates instances against it and passes the values in <c>initialize</c>.</summary>
/// <param name="Default">The value of an instance that sets none (of the setting's type); null: none.</param>
public sealed record PluginSettingField(
    string Name, string Label, string Type, bool Required, JsonElement? Default, IReadOnlyList<PluginSettingOption> Options, string? Help);

/// <summary>
/// A plugin's <c>telltail-plugin.json</c> (<see cref="PluginProtocol.ManifestFileName"/>), in the plugin's folder: who it
/// is, what it can do, how to start it and the settings of its instances.
/// </summary>
/// <param name="Command">
/// The program to start: a path relative to the plugin's folder (inside it), or a bare program name (<c>dotnet</c>,
/// <c>python3</c>, <c>node</c>) found on the server's <c>PATH</c> when the folder has no such file.
/// </param>
/// <param name="Args">Arguments; the working directory is the plugin's folder, so relative file names resolve there.</param>
public sealed partial record PluginManifest(
    string Id,
    string Name,
    string Version,
    string? Description,
    int Protocol,
    IReadOnlyList<string> Capabilities,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<PluginSettingField> Settings)
{
    public const int MaxIdLength = 64;
    public const int MaxNameLength = 100;
    public const int MaxVersionLength = 50;
    public const int MaxDescriptionLength = 1000;
    public const int MaxArgs = 50;
    public const int MaxArgLength = 1000;
    public const int MaxSettings = 50;
    public const int MaxOptions = 100;
    public const int MaxTextLength = 1000;

    /// <summary>Largest manifest file read.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>Reads a manifest; null with <paramref name="error"/> (what is wrong, for an Admin) when it isn't valid.</summary>
    public static PluginManifest? TryParse(ReadOnlySpan<byte> utf8, out string? error)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return Read(document.RootElement, out error);
        }
        catch (JsonException ex)
        {
            error = $"Not valid JSON: {ex.Message}";
            return null;
        }
        catch (InvalidOperationException ex)
        {
            // A value of an unexpected kind that the checks in Read missed: still only an invalid manifest.
            error = $"Not a valid manifest: {ex.Message}";
            return null;
        }
    }

    private static PluginManifest? Read(JsonElement root, out string? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The manifest must be a JSON object.";
            return null;
        }

        var id = Text(root, "id");
        if (id is null || id.Length > MaxIdLength || !IdPattern().IsMatch(id))
        {
            error = $"id: use 1–{MaxIdLength} lower-case letters, digits, '.', '-' or '_', starting with a letter or digit.";
            return null;
        }

        var name = Text(root, "name") ?? id;
        if (name.Length > MaxNameLength || name.Any(char.IsControl))
        {
            error = $"name: use at most {MaxNameLength} characters.";
            return null;
        }

        var version = Text(root, "version") ?? "";
        if (version.Length > MaxVersionLength || version.Any(char.IsControl))
        {
            error = $"version: use at most {MaxVersionLength} characters.";
            return null;
        }

        var description = Text(root, "description");
        if (description is not null && description.Length > MaxDescriptionLength)
        {
            error = $"description: use at most {MaxDescriptionLength} characters.";
            return null;
        }

        if (!root.TryGetProperty("protocol", out var protocolElement) || !protocolElement.TryInt32(out var protocol))
        {
            error = $"protocol: required, the number {PluginProtocol.Version}.";
            return null;
        }

        if (protocol != PluginProtocol.Version)
        {
            error = $"protocol: this server speaks protocol {PluginProtocol.Version}, the plugin {protocol}.";
            return null;
        }

        var capabilities = Strings(root, "capabilities");
        if (capabilities is null || capabilities.Count == 0 || capabilities.Any(c => !PluginProtocol.Capabilities.Contains(c))
            || capabilities.Distinct().Count() != capabilities.Count)
        {
            error = $"capabilities: list one or more of {string.Join(", ", PluginProtocol.Capabilities)}.";
            return null;
        }

        var command = Text(root, "command");
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxArgLength || command.Any(char.IsControl))
        {
            error = "command: required, the program to start.";
            return null;
        }

        var args = root.TryGetProperty("args", out _) ? Strings(root, "args") : [];
        if (args is null || args.Count > MaxArgs || args.Any(a => a.Length > MaxArgLength || a.Contains('\0')))
        {
            error = $"args: a list of at most {MaxArgs} strings.";
            return null;
        }

        var settings = new List<PluginSettingField>();
        if (root.TryGetProperty("settings", out var settingsElement))
        {
            if (settingsElement.ValueKind != JsonValueKind.Array || settingsElement.GetArrayLength() > MaxSettings)
            {
                error = $"settings: a list of at most {MaxSettings} settings.";
                return null;
            }

            foreach (var item in settingsElement.EnumerateArray())
            {
                if (ReadSetting(item, out error) is not { } field)
                {
                    return null;
                }

                if (settings.Any(s => string.Equals(s.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"settings: {field.Name} is listed twice.";
                    return null;
                }

                settings.Add(field);
            }
        }

        return new PluginManifest(id, name, version, description, protocol, capabilities, command, args, settings);
    }

    private static PluginSettingField? ReadSetting(JsonElement item, out string? error)
    {
        error = null;
        var name = item.ValueKind == JsonValueKind.Object ? Text(item, "name") : null;
        if (name is null || !SettingNamePattern().IsMatch(name))
        {
            error = "settings: each needs a name of 1–64 letters, digits or '_', starting with a letter.";
            return null;
        }

        var type = Text(item, "type") ?? PluginSettingTypes.String;
        if (!PluginSettingTypes.All.Contains(type))
        {
            error = $"settings.{name}.type: one of {string.Join(", ", PluginSettingTypes.All)}.";
            return null;
        }

        var label = Text(item, "label") ?? name;
        var help = Text(item, "help");
        if (label.Length > MaxNameLength || (help?.Length ?? 0) > MaxTextLength)
        {
            error = $"settings.{name}: label at most {MaxNameLength} characters, help at most {MaxTextLength}.";
            return null;
        }

        var required = item.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True;
        var options = new List<PluginSettingOption>();
        if (type == PluginSettingTypes.Select)
        {
            if (!item.TryGetProperty("options", out var o) || o.ValueKind != JsonValueKind.Array || o.GetArrayLength() is 0 or > MaxOptions)
            {
                error = $"settings.{name}.options: a select needs 1–{MaxOptions} options.";
                return null;
            }

            foreach (var option in o.EnumerateArray())
            {
                var (value, optionLabel) = option.ValueKind switch
                {
                    JsonValueKind.String => (option.GetString(), option.GetString()),
                    JsonValueKind.Object => (Text(option, "value"), Text(option, "label") ?? Text(option, "value")),
                    _ => (null, null),
                };
                if (string.IsNullOrEmpty(value) || value.Length > MaxNameLength || optionLabel!.Length > MaxNameLength
                    || options.Any(x => x.Value == value))
                {
                    error = $"settings.{name}.options: each a distinct string (or {{ value, label }}) of at most {MaxNameLength} characters.";
                    return null;
                }

                options.Add(new PluginSettingOption(value, optionLabel));
            }
        }

        JsonElement? defaultValue = null;
        if (item.TryGetProperty("default", out var d) && d.ValueKind != JsonValueKind.Null)
        {
            var ok = type switch
            {
                PluginSettingTypes.Number => d.ValueKind == JsonValueKind.Number,
                PluginSettingTypes.Boolean => d.ValueKind is JsonValueKind.True or JsonValueKind.False,
                PluginSettingTypes.Select => d.ValueKind == JsonValueKind.String && options.Any(x => x.Value == d.GetString()),
                PluginSettingTypes.Secret => false,
                _ => d.ValueKind == JsonValueKind.String && d.GetString()!.Length <= MaxTextLength,
            };
            if (!ok)
            {
                error = type == PluginSettingTypes.Secret
                    ? $"settings.{name}.default: a secret can't have a default."
                    : $"settings.{name}.default: must be a {type}{(type == PluginSettingTypes.Select ? " option" : "")}.";
                return null;
            }

            defaultValue = d.Clone();
        }

        return new PluginSettingField(name, label, type, required, defaultValue, options, help);
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;

    private static List<string>? Strings(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            list.Add(item.GetString()!);
        }

        return list;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex SettingNamePattern();
}
