using System.Security;
using Microsoft.Win32;

namespace Tidy.Core.Startup;

/// <summary>
/// Turns startup entries on and off with the switch Windows already has for each, so nothing
/// is deleted and the change shows in Task Manager, Settings → Apps → Startup or Task Scheduler,
/// where it can be undone too.
/// </summary>
public static class StartupSwitch
{
    /// <summary>Turns <paramref name="item"/> on or off. Returns why it couldn't, or null.</summary>
    public static string? Apply(StartupPlaces places, StartupItem item, bool enable, DateTime nowUtc)
    {
        try
        {
            switch (item.Source)
            {
                case StartupSource.Registry:
                    var (label, name) = Split(item.Id["run:".Length..]);
                    var approved = label switch
                    {
                        "HKCU" => (places.User, "Run"),
                        "HKLM" => (places.Machine, "Run"),
                        "HKLM32" => (places.Machine, "Run32"),
                        _ => throw new InvalidDataException($"Unknown Run key '{label}'"),
                    };
                    return SetApproved(approved.Item1, approved.Item2, name, enable, nowUtc);
                case StartupSource.StartupFolder:
                    var (folder, file) = Split(item.Id["folder:".Length..]);
                    return SetApproved(folder == "all" ? places.Machine : places.User, "StartupFolder", file, enable, nowUtc);
                case StartupSource.StoreApp:
                    var (family, task) = Split(item.Id["store:".Length..]);
                    using (var key = places.User.CreateSubKey($@"{StartupPlaces.StoreTasksKey}\{family}\{task}"))
                    {
                        // 2 is on; 1 is "turned off by the user", which only the user can turn back on.
                        key.SetValue("State", enable ? 2 : 1, RegistryValueKind.DWord);
                    }
                    return null;
                case StartupSource.ScheduledTask:
                    return LogonTasks.SetEnabled(item.Id["task:".Length..], enable);
                default:
                    throw new ArgumentOutOfRangeException(nameof(item));
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException)
        {
            return "Windows didn't allow the change.";
        }
        catch (IOException e)
        {
            return e.Message;
        }
    }

    private static string? SetApproved(RegistryKey root, string list, string name, bool enable, DateTime nowUtc)
    {
        using var key = root.CreateSubKey($@"{StartupPlaces.ApprovedKey}\{list}");
        key.SetValue(name, StartupApproved.Value(enable, nowUtc), RegistryValueKind.Binary);
        return null;
    }

    /// <summary><c>HKCU:Steam</c> is HKCU and Steam; the name after the first colon may hold colons itself.</summary>
    private static (string, string) Split(string rest)
    {
        var colon = rest.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 ? (rest[..colon], rest[(colon + 1)..]) : throw new InvalidDataException($"Malformed startup item '{rest}'");
    }
}
