using System.Text.Json;
using System.Text.Json.Serialization;
using Tidy.Core.Models;

namespace Tidy.Core.Startup;

public sealed record KnownStartupEntry
{
    /// <summary>Program file names, or prefixes of the entry's own name (a Run value, a package or a task ID), matched case-insensitively.</summary>
    [JsonPropertyName("match")] public required string[] Match { get; init; }
    /// <summary>Friendly name, or null to keep the program's own.</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("tier")] public required string Tier { get; init; }
    [JsonPropertyName("explanation")] public required string Explanation { get; init; }

    public SafetyLevel Safety => Tier switch
    {
        "safe" => SafetyLevel.Safe,
        "medium" => SafetyLevel.CheckFirst,
        _ => throw new InvalidDataException($"Unknown tier '{Tier}' on {string.Join(", ", Match)}"),
    };
}

/// <summary>
/// What Tidy knows about things that start with Windows: programs whose startup entry is
/// safe or worth checking before turning off, and programs that are never offered because
/// Windows, security software or a device needs them running.
/// </summary>
public sealed class StartupCatalog
{
    /// <summary>Program file names never offered: Windows Security, antivirus, input methods, touchpad and audio drivers' helpers.</summary>
    [JsonPropertyName("never")] public required List<string> Never { get; init; }
    [JsonPropertyName("known")] public required List<KnownStartupEntry> Known { get; init; }

    private static readonly Lazy<StartupCatalog> Embedded = new(() =>
    {
        using var stream = typeof(StartupCatalog).Assembly.GetManifestResourceStream("Tidy.Core.startup.json")
            ?? throw new InvalidOperationException("startup.json is not embedded");
        var catalog = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.StartupCatalog)
            ?? throw new InvalidDataException("startup.json is empty");
        foreach (var entry in catalog.Known) _ = entry.Safety;
        return catalog;
    });

    public static StartupCatalog Default => Embedded.Value;

    public bool IsProtected(string? programPath) =>
        programPath is not null && Never.Contains(Path.GetFileName(programPath), StringComparer.OrdinalIgnoreCase);

    /// <summary>The entry for a program, by its file name, or for the startup entry's own name.</summary>
    public KnownStartupEntry? KnownFor(string? programPath, string entryName)
    {
        var file = programPath is null ? null : Path.GetFileName(programPath);
        return Known.FirstOrDefault(k => k.Match.Any(m => string.Equals(m, file, StringComparison.OrdinalIgnoreCase)))
            ?? Known.FirstOrDefault(k => k.Match.Any(m => entryName.StartsWith(m, StringComparison.OrdinalIgnoreCase)));
    }
}
