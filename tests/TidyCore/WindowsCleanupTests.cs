using Microsoft.Win32;
using Tidy.Core.Catalog;
using Tidy.Core.WindowsCleanup;

namespace Tidy.Core.Tests;

public sealed class WindowsCleanupTests
{
    [Fact]
    public void EveryEntryNamesADiskCleanupHandlerAndATier()
    {
        var keys = CleanupCatalog.Default.WindowsCleanup.Select(e => e.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.DoesNotContain("DownloadsFolder", keys);
        Assert.All(CleanupCatalog.Default.WindowsCleanup, e => Assert.True(Enum.IsDefined(e.Safety)));
    }

    /// <summary>Delivery Optimization reports its size to anyone, so the real handler can be checked without elevating.</summary>
    [Fact]
    public void MeasuresARealWindowsHandler()
    {
        const string key = "Delivery Optimization Files";
        using var registered = Registry.LocalMachine.OpenSubKey($@"{DiskCleanupHandlers.VolumeCachesKey}\{key}");
        Assert.SkipWhen(registered is null, "This Windows has no Delivery Optimization handler.");

        var size = new DiskCleanupHandlers().Measure(key, Path.GetPathRoot(Environment.SystemDirectory)!);
        // A handler with nothing to delete answers S_FALSE, which reads as no size: a fresh CI image may have none.
        Assert.SkipWhen(size is null, "Delivery Optimization has nothing to measure on this PC.");
        Assert.True(size >= 0, $"Measured {size} bytes.");
    }
}
