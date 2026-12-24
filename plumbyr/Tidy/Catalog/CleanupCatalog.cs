using System.Text.Json;
using System.Text.Json.Serialization;
using Tidy.Core.Models;

namespace Tidy.Core.Catalog;

/// <summary>
/// One of Windows' own Disk Cleanup handlers Tidy may run, by the name of its key under
/// <c>Explorer\VolumeCaches</c>. Windows decides what each one removes; Tidy passes no paths.
/// </summary>
public sealed record WindowsCleanupEntry
{
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("tier")] public required string Tier { get; init; }
    [JsonPropertyName("explanation")] public required string Explanation { get; init; }

    public SafetyLevel Safety => Tier switch
    {
        "safe" => SafetyLevel.Safe,
        "medium" => SafetyLevel.CheckFirst,
        _ => throw new InvalidDataException($"Unknown tier '{Tier}' on {Key}"),
    };
}

/// <summary>
/// The Windows Cleanup section of Tidy's catalog: the only Disk Cleanup handlers that may be
/// measured or run, each with a name, a tier and a plain-language explanation. A handler
/// missing from here is never offered.
/// </summary>
public sealed class CleanupCatalog
{
    [JsonPropertyName("windowsCleanup")] public required List<WindowsCleanupEntry> WindowsCleanup { get; init; }

    private static readonly Lazy<CleanupCatalog> Embedded = new(LoadEmbedded);

    public static CleanupCatalog Default => Embedded.Value;

    private static CleanupCatalog LoadEmbedded()
    {
        using var stream = typeof(CleanupCatalog).Assembly.GetManifestResourceStream("Tidy.Core.catalog.json")
            ?? throw new InvalidOperationException("catalog.json is not embedded");
        var catalog = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.CleanupCatalog)
            ?? throw new InvalidDataException("catalog.json is empty");
        foreach (var entry in catalog.WindowsCleanup) _ = entry.Safety;
        return catalog;
    }
}
