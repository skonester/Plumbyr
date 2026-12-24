namespace Tidy.Core.Platform;

public static class CommandLine
{
    /// <summary>
    /// Splits a command the way the registry stores them, quoted or not, into the program and
    /// its arguments: <c>C:\Program Files\App\app.exe --hidden</c> is <c>C:\Program Files\App\app.exe</c>
    /// and <c>--hidden</c>. Environment variables are expanded.
    /// </summary>
    public static (string File, string Arguments) Split(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        if (command.StartsWith('"'))
        {
            var close = command.IndexOf('"', 1);
            return close > 0 ? (command[1..close], command[(close + 1)..].Trim()) : (command.Trim('"'), "");
        }
        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        var end = exe >= 0 ? exe + 4 : command.IndexOf(' ', StringComparison.Ordinal);
        if (end <= 0 || end >= command.Length) return (command, "");
        return (command[..end], command[end..].Trim());
    }
}
