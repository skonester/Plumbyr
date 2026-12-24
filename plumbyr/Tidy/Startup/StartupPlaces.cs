using Microsoft.Win32;

namespace Tidy.Core.Startup;

/// <summary>
/// Where startup entries and their switches live: the registry roots for your account and for
/// everyone, and the two Startup folders. Tests point these at a throwaway key and folders.
/// </summary>
public sealed record StartupPlaces(RegistryKey User, RegistryKey Machine, RegistryKey Machine32, string UserFolder, string CommonFolder)
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    /// <summary>Task Manager and Settings keep each entry's on/off switch here, beside the entry itself.</summary>
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    /// <summary>Each Store app's startup task state, which Settings → Apps → Startup changes.</summary>
    public const string StoreTasksKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    public static StartupPlaces Current() => new(
        RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32),
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup));
}

/// <summary>
/// The 12-byte StartupApproved value Task Manager writes for a Run entry or Startup folder file.
/// An even first byte means on, an odd one off; when off, bytes 4 to 11 hold when it was turned off.
/// No value at all means on.
/// </summary>
public static class StartupApproved
{
    public static bool IsEnabled(byte[]? value) => value is not { Length: > 0 } || (value[0] & 1) == 0;

    public static DateTime? TurnedOffUtc(byte[]? value)
    {
        if (IsEnabled(value) || value!.Length < 12) return null;
        var ticks = BitConverter.ToInt64(value, 4);
        return ticks > 0 && ticks < DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(ticks) : null;
    }

    public static byte[] Value(bool enabled, DateTime nowUtc)
    {
        var value = new byte[12];
        value[0] = enabled ? (byte)2 : (byte)3;
        if (!enabled) BitConverter.GetBytes(nowUtc.ToFileTimeUtc()).CopyTo(value, 4);
        return value;
    }
}
