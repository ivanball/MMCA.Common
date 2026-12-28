using System.Text.Json;

namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// A host's <c>appsettings</c> files, layered as the host layers them and read into the flat,
/// case-insensitive <c>Section:Key</c> form configuration has. Read with <c>System.Text.Json</c>, because
/// this package takes no reference on the configuration packages (see its csproj).
/// </summary>
internal static class HostSettingsFiles
{
    private const string BaseFile = "appsettings.json";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>The base file alone, then the base file under each environment's own, with the names of the files.</summary>
    internal static IEnumerable<(string Files, Dictionary<string, string?> Settings)> EveryEnvironment(string hostDirectory)
    {
        yield return (BaseFile, Read(Path.Combine(hostDirectory, BaseFile)));

        foreach (var file in Directory.GetFiles(hostDirectory, "appsettings.*.json").Order(StringComparer.Ordinal))
        {
            yield return ($"{BaseFile} + {Path.GetFileName(file)}", Read(Path.Combine(hostDirectory, BaseFile), file));
        }
    }

    /// <summary>What the host reads in Development: the base file under the Development one, when there is one.</summary>
    internal static Dictionary<string, string?> Development(string hostDirectory)
    {
        var development = Path.Combine(hostDirectory, "appsettings.Development.json");
        return File.Exists(development)
            ? Read(Path.Combine(hostDirectory, BaseFile), development)
            : Read(Path.Combine(hostDirectory, BaseFile));
    }

    /// <summary>The settings of the files, a later file over an earlier one. A missing file throws.</summary>
    internal static Dictionary<string, string?> Read(params string[] files)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file), JsonOptions);
            Flatten(document.RootElement, string.Empty, settings);
        }

        return settings;
    }

    /// <summary>The keys directly under a section, an entry with nothing in it included.</summary>
    internal static List<string> Children(IReadOnlyDictionary<string, string?> settings, string section) =>
        [.. settings.Keys
            .Where(key => key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase))
            .Select(key => key[(section.Length + 1)..].Split(':')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
        ];

    private static void Flatten(JsonElement element, string path, Dictionary<string, string?> settings)
    {
        List<(string Key, JsonElement Value)> children = [];
        if (element.ValueKind == JsonValueKind.Object)
        {
            children = [.. element.EnumerateObject().Select(property => (property.Name, property.Value))];
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            children = [.. element.EnumerateArray().Select((item, index) => ($"{index}", item))];
        }

        foreach (var (key, value) in children)
        {
            Flatten(value, path.Length == 0 ? key : $"{path}:{key}", settings);
        }

        if (children.Count == 0 && path.Length > 0)
        {
            settings[path] = element.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null
                ? null
                : element.ToString();
        }
    }
}
