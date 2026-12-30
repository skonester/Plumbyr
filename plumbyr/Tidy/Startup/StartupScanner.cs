using System.Diagnostics;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Tidy.Core.Apps;
using Tidy.Core.Platform;
using Windows.Management.Deployment;

namespace Tidy.Core.Startup;

/// <summary>
/// Everything that starts when you sign in: Run keys, the Startup folders, Store apps' startup
/// tasks and Task Scheduler tasks with a logon trigger, the same list Task Manager's Startup
/// tab shows plus the tasks it leaves out. Windows' own entries, security software, input
/// methods and drivers' helpers are never listed.
/// </summary>
public sealed class StartupScanner(StartupCatalog catalog, AppCatalog apps)
{
    public StartupPlaces Places { get; internal init; } = StartupPlaces.Current();
    /// <summary>Task Scheduler's tasks as XML; tests hand in their own.</summary>
    internal Func<string?> TasksXml { get; init; } = LogonTasks.QueryXml;
    /// <summary>Looking up each Store app's logo reads its folder; turn it off when no icon is shown.</summary>
    public bool ResolveIcons { get; init; } = true;
    internal bool IncludeStoreApps { get; init; } = true;

    public IEnumerable<StartupItem> Scan(CancellationToken cancellation = default)
    {
        var all = ScanRunKeys()
            .Concat(ScanFolder(Places.UserFolder, "user", Places.User, forEveryone: false))
            .Concat(ScanFolder(Places.CommonFolder, "all", Places.Machine, forEveryone: true))
            .Concat(IncludeStoreApps ? ScanStoreApps(cancellation) : [])
            .Concat(ScanTasks());
        foreach (var item in all)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!IsProtected(item)) yield return item;
        }
    }

    /// <summary>Windows' own programs, drivers' helpers and anything on the catalog's never list.</summary>
    internal bool IsProtected(StartupItem item)
    {
        if (catalog.IsProtected(item.ProgramPath)) return true;
        if (item.ProgramPath is not { } program) return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // Drivers install their helpers into the driver store; turning those off breaks the device.
        if (PathUtil.IsSameOrUnder(program, Path.Combine(Environment.SystemDirectory, "DriverStore"))) return true;
        // Windows' own programs, but not the hosts other apps run their scripts with.
        return PathUtil.IsSameOrUnder(program, windows) && item.Publisher.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
            && !ScriptHosts.Contains(Path.GetFileName(program), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Windows programs other apps start their scripts with, so one running says nothing about which app it's for.</summary>
    internal static readonly string[] ScriptHosts = ["cmd.exe", "powershell.exe", "wscript.exe", "cscript.exe", "mshta.exe", "conhost.exe", "explorer.exe"];

    // MARK: Run keys

    private IEnumerable<StartupItem> ScanRunKeys()
    {
        (RegistryKey Root, string Label, string Approved, bool ForEveryone)[] keys =
        [
            (Places.User, "HKCU", "Run", false),
            (Places.Machine, "HKLM", "Run", true),
            (Places.Machine32, "HKLM32", "Run32", true),
        ];
        foreach (var (root, label, approvedName, forEveryone) in keys)
        {
            using var run = root.OpenSubKey(StartupPlaces.RunKey);
            if (run is null) continue;
            using var approved = (forEveryone ? Places.Machine : Places.User).OpenSubKey($@"{StartupPlaces.ApprovedKey}\{approvedName}");
            foreach (var name in run.GetValueNames())
            {
                if (name.Length == 0 || run.GetValue(name) is not string command || string.IsNullOrWhiteSpace(command)) continue;
                var state = approved?.GetValue(name) as byte[];
                yield return Describe($"run:{label}:{name}", StartupSource.Registry, name, command, TargetOf(command)) with
                {
                    IsEnabled = StartupApproved.IsEnabled(state),
                    TurnedOffUtc = StartupApproved.TurnedOffUtc(state),
                    ForEveryone = forEveryone,
                };
            }
        }
    }

    /// <summary>The program a command starts, when it's on this PC; for <c>rundll32 x.dll,Entry</c>, the DLL.</summary>
    internal static string? ProgramOf(string command) => TargetOf(command) is { } target && File.Exists(target) ? target : null;

    /// <summary>The program a command names, whether or not it's still there.</summary>
    internal static string? TargetOf(string command)
    {
        var (file, arguments) = CommandLine.Split(command);
        if (Path.GetFileName(file).Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) && arguments.Length > 0)
        {
            var comma = arguments.IndexOf(',', StringComparison.Ordinal);
            file = CommandLine.Split(comma > 0 ? arguments[..comma] : arguments).File;
        }
        else if (!Path.IsPathFullyQualified(file))
        {
            file = Path.Combine(Environment.SystemDirectory, file);
        }
        return PathUtil.Normalize(file);
    }

    // MARK: Startup folders

    private IEnumerable<StartupItem> ScanFolder(string folder, string label, RegistryKey approvedRoot, bool forEveryone)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) yield break;
        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(folder).EnumerateFiles().Where(f => !f.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        using var approved = approvedRoot.OpenSubKey($@"{StartupPlaces.ApprovedKey}\StartupFolder");
        foreach (var file in files)
        {
            var program = file.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutIndex.Read(file.FullName).Target : file.FullName;
            var state = approved?.GetValue(file.Name) as byte[];
            var item = Describe($"folder:{label}:{file.Name}", StartupSource.StartupFolder, Path.GetFileNameWithoutExtension(file.Name), file.FullName, PathUtil.Normalize(program));
            // A shortcut's own name is the one you gave it; its program may be a host like AutoHotkey.
            yield return item with
            {
                Name = item.Known?.Name ?? Path.GetFileNameWithoutExtension(file.Name),
                IsEnabled = StartupApproved.IsEnabled(state),
                TurnedOffUtc = StartupApproved.TurnedOffUtc(state),
                AddedUtc = file.CreationTimeUtc,
                ForEveryone = forEveryone,
                IconPath = program is not null && File.Exists(program) ? program : file.FullName,
            };
        }
    }

    // MARK: Store apps

    private IEnumerable<StartupItem> ScanStoreApps(CancellationToken cancellation)
    {
        List<Windows.ApplicationModel.Package> packages;
        try
        {
            packages = new PackageManager().FindPackagesForUser(string.Empty).Where(p => !p.IsFramework && !p.IsResourcePackage).ToList();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            yield break;
        }
        using var states = Places.User.OpenSubKey(StartupPlaces.StoreTasksKey);
        foreach (var package in packages)
        {
            cancellation.ThrowIfCancellationRequested();
            if (apps.IsProtectedPackage(package.Id.Name)) continue;
            foreach (var item in ReadPackage(package, states)) yield return item;
        }
    }

    private List<StartupItem> ReadPackage(Windows.ApplicationModel.Package package, RegistryKey? states)
    {
        var items = new List<StartupItem>();
        try
        {
            var folder = package.InstalledPath;
            var manifest = Path.Combine(folder, "AppxManifest.xml");
            if (!File.Exists(manifest)) return items;
            var family = package.Id.FamilyName;
            var displayName = NonEmpty(package.DisplayName) ?? package.Id.Name;
            // A task an app declares for each of its entry points is still one task.
            foreach (var task in StartupTasks(XDocument.Load(manifest)).DistinctBy(t => t.TaskId, StringComparer.OrdinalIgnoreCase))
            {
                using var stateKey = states?.OpenSubKey($@"{family}\{task.TaskId}");
                var state = stateKey?.GetValue("State") as int? ?? (task.EnabledByDefault ? 2 : 0);
                // 3 and 4: the organization's policy decides, so it isn't the user's to change.
                if (state is 3 or 4) continue;
                var program = task.Executable is { } exe ? PathUtil.Normalize(Path.Combine(folder, exe)) : null;
                var known = catalog.KnownFor(program, package.Id.Name) ?? catalog.KnownFor(null, task.TaskId);
                items.Add(new StartupItem
                {
                    Id = $"store:{family}:{task.TaskId}",
                    Source = StartupSource.StoreApp,
                    Name = known?.Name ?? displayName,
                    Publisher = NonEmpty(package.PublisherDisplayName) ?? "",
                    Command = program ?? family,
                    ProgramPath = program,
                    AppFolder = PathUtil.Normalize(folder),
                    IconPath = ResolveIcons ? AppScanner.LogoPath(package) : null,
                    IsEnabled = state == 2,
                    AddedUtc = package.InstalledDate.UtcDateTime,
                    Known = known,
                });
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Runtime.InteropServices.COMException or IOException or XmlException)
        {
        }
        return items;
    }

    internal sealed record ManifestTask(string TaskId, bool EnabledByDefault, string? Executable);

    /// <summary>The <c>windows.startupTask</c> extensions a package declares, in any of the manifest namespaces that define one.</summary>
    internal static IEnumerable<ManifestTask> StartupTasks(XDocument manifest)
    {
        foreach (var extension in manifest.Descendants().Where(e => e.Name.LocalName == "Extension" && (string?)e.Attribute("Category") == "windows.startupTask"))
        {
            var task = extension.Elements().FirstOrDefault(e => e.Name.LocalName == "StartupTask");
            if (task?.Attribute("TaskId")?.Value is not { Length: > 0 } id) continue;
            var executable = (string?)extension.Attribute("Executable")
                ?? (string?)extension.Ancestors().FirstOrDefault(a => a.Name.LocalName == "Application")?.Attribute("Executable");
            yield return new ManifestTask(id, string.Equals((string?)task.Attribute("Enabled"), "true", StringComparison.OrdinalIgnoreCase), executable);
        }
    }

    // MARK: Scheduled tasks

    private IEnumerable<StartupItem> ScanTasks()
    {
        if (TasksXml() is not { } xml) yield break;
        using var user = WindowsIdentity.GetCurrent();
        foreach (var task in LogonTasks.Parse(xml, user))
        {
            // The command may or may not be quoted already.
            var command = task.Command is null ? "" : (task.Command.StartsWith('"') ? $"{task.Command} {task.Arguments}" : $"\"{task.Command}\" {task.Arguments}").Trim();
            var program = task.Command is null ? null : TargetOf(command);
            var leaf = task.Path[(task.Path.LastIndexOf('\\') + 1)..];
            var item = Describe($"task:{task.Path}", StartupSource.ScheduledTask, leaf, command, program) with
            {
                IsEnabled = task.IsEnabled,
                AddedUtc = task.RegisteredUtc,
                ForEveryone = task.ForEveryone,
            };
            yield return item.Publisher.Length == 0 && task.Author is { } author ? item with { Publisher = author } : item;
        }
    }

    // MARK: Describing

    /// <summary>
    /// Names an entry after its program, as Task Manager does: the catalog's name, then the
    /// program's description. An entry whose program is gone does nothing, so it's safe to turn off.
    /// </summary>
    private StartupItem Describe(string id, StartupSource source, string entryName, string command, string? target)
    {
        var program = target is not null && File.Exists(target) ? target : null;
        var known = catalog.KnownFor(target, entryName);
        // cmd.exe or PowerShell running a script says nothing about whose script it is.
        var hosted = program is not null && ScriptHosts.Contains(Path.GetFileName(program), StringComparer.OrdinalIgnoreCase);
        var (description, company) = hosted ? (null, null) : VersionInfo(program);
        return new StartupItem
        {
            Id = id,
            Source = source,
            Name = known?.Name ?? description ?? entryName,
            Publisher = company ?? "",
            Command = command,
            ProgramPath = program,
            IsProgramMissing = target is not null && program is null,
            // A script or DLL runs inside a shared host, so only a program has a folder of its own.
            AppFolder = program is not null && program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? OwnFolder(program) : null,
            IconPath = program,
            Known = known,
        };
    }

    private static (string? Description, string? Company) VersionInfo(string? program)
    {
        if (program is null) return (null, null);
        try
        {
            var info = FileVersionInfo.GetVersionInfo(program);
            return (NonEmpty(info.FileDescription) ?? NonEmpty(info.ProductName), NonEmpty(info.CompanyName));
        }
        catch (FileNotFoundException)
        {
            return (null, null);
        }
    }

    /// <summary>The program's folder, unless it's one many programs share, where its neighbours aren't its own.</summary>
    internal static string? OwnFolder(string program)
    {
        var folder = Path.GetDirectoryName(program);
        if (folder is null || folder.Length <= 3 || AppScanner.IsSharedFolder(folder)) return null;
        if (PathUtil.IsSameOrUnder(folder, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return null;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] shared = [local, Path.Combine(local, "Programs"), Path.Combine(local, @"Microsoft\WindowsApps"), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)];
        return shared.Any(s => PathUtil.AreSame(folder, s)) ? null : folder;
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? null : value.Trim();
}
