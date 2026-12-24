using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Tidy.Core.Startup;

/// <summary>
/// What Windows recorded each program using in the first minutes after a sign-in: CPU time
/// and bytes read from disk. Task Manager's "Startup impact" is a rating made from these same
/// records; Tidy shows the numbers. Only administrators can read them.
/// </summary>
public static class SignInRecords
{
    public static string Folder => Path.Combine(Environment.SystemDirectory, @"wdi\LogFiles\StartupInfo");

    /// <summary>The most recent sign-in's records for the account with this SID, or an empty list when Windows kept none.</summary>
    public static List<SignInProcess> Read(string sid)
    {
        if (!Directory.Exists(Folder)) return [];
        var latest = new DirectoryInfo(Folder).EnumerateFiles($"{sid}_StartupInfo*.xml")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();
        if (latest is null) return [];
        try
        {
            return Parse(XDocument.Load(latest.FullName));
        }
        catch (XmlException)
        {
            return [];
        }
    }

    /// <summary>
    /// Each <c>Process</c> element names its program and holds <c>CpuUsage</c> and <c>DiskUsage</c>,
    /// each with its unit: Windows 11 writes CPU in microseconds (<c>Units="us"</c>) and disk in bytes.
    /// </summary>
    internal static List<SignInProcess> Parse(XDocument document) =>
        document.Descendants()
            .Where(e => e.Name.LocalName == "Process" && e.Attribute("Name")?.Value is { Length: > 0 })
            .Select(e => new SignInProcess(e.Attribute("Name")!.Value.Trim(), Milliseconds(Child(e, "CpuUsage")), Bytes(Child(e, "DiskUsage"))))
            .Where(p => p.CpuMilliseconds > 0 || p.DiskBytes > 0)
            .ToList();

    private static XElement? Child(XElement process, string name) => process.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static long Milliseconds(XElement? usage) => (string?)usage?.Attribute("Units") switch
    {
        "us" => Number(usage) / 1000,
        "ms" or null => Number(usage),
        // A unit Tidy doesn't know is left out rather than shown wrong.
        _ => 0,
    };

    private static long Bytes(XElement? usage) => (string?)usage?.Attribute("Units") is "bytes" or null ? Number(usage) : 0;

    private static long Number(XElement? element) =>
        long.TryParse(element?.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : 0;
}
