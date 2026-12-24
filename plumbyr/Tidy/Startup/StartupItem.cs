using Tidy.Core.Models;

namespace Tidy.Core.Startup;

public enum StartupSource
{
    /// <summary>A value in a Run key, switched in the matching StartupApproved key as Task Manager does.</summary>
    Registry,
    /// <summary>A file or shortcut in a Startup folder, switched in StartupApproved too.</summary>
    StartupFolder,
    /// <summary>A Store app's startup task, switched where Settings → Apps → Startup keeps it.</summary>
    StoreApp,
    /// <summary>A Task Scheduler task that runs when you sign in, switched by enabling or disabling the task.</summary>
    ScheduledTask,
}

/// <summary>
/// One thing that starts when you sign in. Turning it off never deletes it: it flips the
/// same switch Task Manager, Settings or Task Scheduler shows, so it can be turned back on there.
/// </summary>
public sealed record StartupItem
{
    /// <summary>
    /// Stable across scans: <c>run:HKCU:Steam</c>, <c>run:HKLM32:Name</c>, <c>folder:user:App.lnk</c>,
    /// <c>store:FamilyName:TaskId</c> or <c>task:\Folder\Name</c>.
    /// </summary>
    public required string Id { get; init; }
    public required StartupSource Source { get; init; }
    public required string Name { get; init; }
    public string Publisher { get; init; } = "";
    /// <summary>What Windows runs, as it is written in the entry.</summary>
    public string Command { get; init; } = "";
    /// <summary>The program (or DLL, or script) the entry starts, when it could be found.</summary>
    public string? ProgramPath { get; init; }
    /// <summary>
    /// The app's own folder, so processes it starts from there count toward its cost. Null when
    /// the program sits in a folder shared with others, like System32.
    /// </summary>
    public string? AppFolder { get; init; }
    public string? IconPath { get; init; }
    /// <summary>The program it names isn't on this PC anymore, usually because its app was uninstalled.</summary>
    public bool IsProgramMissing { get; init; }
    public bool IsEnabled { get; init; }
    /// <summary>When the entry appeared, where Windows records it: a Startup folder file, a task's registration, a Store app's install.</summary>
    public DateTime? AddedUtc { get; init; }
    /// <summary>When it was last turned off in Task Manager or Settings, from StartupApproved.</summary>
    public DateTime? TurnedOffUtc { get; init; }
    /// <summary>It starts for every account on this PC, so changing it needs administrator rights.</summary>
    public bool ForEveryone { get; init; }
    public KnownStartupEntry? Known { get; init; }

    public SafetyLevel Safety => IsProgramMissing ? SafetyLevel.Safe : Known?.Safety ?? SafetyLevel.CheckFirst;

    public string Explanation => IsProgramMissing
        ? "The program it starts isn't on this PC anymore, so it does nothing. Its app was probably uninstalled."
        : Known?.Explanation ?? "Plumbyr doesn't know this one. If something breaks after you turn it off, turn it back on.";
}
