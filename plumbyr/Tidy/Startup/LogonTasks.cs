using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Tidy.Core.Startup;

/// <summary>A Task Scheduler task that runs when you sign in.</summary>
public sealed record LogonTask(string Path, bool IsEnabled, string? Command, string? Arguments, string? Author, DateTime? RegisteredUtc, bool ForEveryone);

/// <summary>
/// Task Scheduler tasks that run when you sign in, read through schtasks like Tidy's own task.
/// Windows' own tasks, in the Microsoft folder, are left out.
/// </summary>
public static class LogonTasks
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>Every task this account can see, as one XML document, or null when Task Scheduler couldn't be asked.</summary>
    public static string? QueryXml()
    {
        var (output, error) = Run("/Query", "/XML", "ONE");
        return error is null ? output : null;
    }

    /// <summary>Turns a task on or off. Returns why it failed, or null.</summary>
    public static string? SetEnabled(string path, bool enabled) => Run("/Change", "/TN", path, enabled ? "/ENABLE" : "/DISABLE").Error;

    /// <summary>
    /// Reads <c>schtasks /query /xml ONE</c>: a <c>Tasks</c> element where each task follows a
    /// comment with its path. A task counts when one of its enabled logon triggers fires for
    /// any user or for <paramref name="user"/>.
    /// </summary>
    internal static List<LogonTask> Parse(string xml, WindowsIdentity user)
    {
        var tasks = new List<LogonTask>();
        XElement root;
        try
        {
            root = XElement.Parse(xml.Trim());
        }
        catch (XmlException)
        {
            return tasks;
        }
        string? path = null;
        foreach (var node in root.Nodes())
        {
            if (node is XComment comment)
            {
                path = comment.Value.Trim();
                continue;
            }
            if (node is not XElement task || path is null) continue;
            var current = path;
            path = null;
            if (current.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
            var logon = task.Element(Ns + "Triggers")?.Elements(Ns + "LogonTrigger")
                .Where(t => !IsFalse(t.Element(Ns + "Enabled")))
                .Where(t => t.Element(Ns + "UserId")?.Value is not { } who || IsUser(who, user))
                .Any() == true;
            if (!logon) continue;
            var exec = task.Element(Ns + "Actions")?.Element(Ns + "Exec");
            var principal = task.Element(Ns + "Principals")?.Element(Ns + "Principal");
            var runsAs = principal?.Element(Ns + "UserId")?.Value;
            var info = task.Element(Ns + "RegistrationInfo");
            tasks.Add(new LogonTask(
                current,
                !IsFalse(task.Element(Ns + "Settings")?.Element(Ns + "Enabled")),
                exec?.Element(Ns + "Command")?.Value.Trim(),
                exec?.Element(Ns + "Arguments")?.Value.Trim(),
                info?.Element(Ns + "Author")?.Value is { } author && !author.StartsWith("$(", StringComparison.Ordinal) ? author.Trim() : null,
                DateTime.TryParse(info?.Element(Ns + "Date")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null,
                // A task that runs as someone else, a group or SYSTEM was set up by an administrator.
                runsAs is null || !IsUser(runsAs, user)));
        }
        return tasks;
    }

    private static bool IsFalse(XElement? element) => string.Equals(element?.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Task Scheduler names a user by SID, <c>PC\name</c> or just <c>name</c>.</summary>
    internal static bool IsUser(string who, WindowsIdentity user)
    {
        who = who.Trim();
        if (string.Equals(who, user.User?.Value, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(who, user.Name, StringComparison.OrdinalIgnoreCase)) return true;
        var name = user.Name[(user.Name.IndexOf('\\', StringComparison.Ordinal) + 1)..];
        return string.Equals(who, name, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Output, string? Error) Run(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // schtasks writes in its console's code page, which is the OEM one.
            StandardOutputEncoding = OemEncoding(),
            StandardErrorEncoding = OemEncoding(),
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0
                ? (output, null)
                : (output, error.Result.Trim() is { Length: > 0 } message ? message.Replace("ERROR: ", "", StringComparison.Ordinal) : $"Task Scheduler failed with code {process.ExitCode}.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return ("", e.Message);
        }
    }

    private static Encoding OemEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return Encoding.Default;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}
