using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Tidy.Core.Platform;

namespace Tidy.Core.Startup;

/// <summary>What an entry's processes used while Tidy watched: memory at the end, and CPU averaged over the whole time.</summary>
public sealed record RunningCost(int Processes, long MemoryBytes, double CpuFraction);

/// <summary>What Windows recorded an entry's processes using in the first minutes after the last sign-in.</summary>
public sealed record SignInCost(long CpuMilliseconds, long DiskBytes);

/// <summary>One program Windows watched at sign-in, from its startup records.</summary>
public sealed record SignInProcess(string Program, long CpuMilliseconds, long DiskBytes);

/// <summary>
/// Measures what startup entries cost, with numbers only: the memory and CPU their running
/// processes use over a short sample, and what Windows recorded them using at sign-in.
/// A process counts toward an entry when it is the entry's program or runs from its app folder,
/// except for script hosts like cmd.exe, which run for many apps at once.
/// </summary>
public static class StartupCost
{
    public static readonly TimeSpan SampleLength = TimeSpan.FromSeconds(5);

    public static bool Owns(StartupItem item, string program) =>
        (item.ProgramPath is { } path && PathUtil.AreSame(path, program) && !StartupScanner.ScriptHosts.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) ||
        (item.AppFolder is { } folder && PathUtil.IsStrictlyUnder(program, folder));

    /// <summary>
    /// Samples every process in this session twice, <see cref="SampleLength"/> apart, and adds up
    /// each item's. Items with no process running are left out.
    /// </summary>
    public static async Task<Dictionary<string, RunningCost>> SampleAsync(IReadOnlyList<StartupItem> items, CancellationToken cancellation)
    {
        var watched = Open();
        try
        {
            var start = Stopwatch.GetTimestamp();
            var before = watched.Select(p => CpuTime(p.Handle)).ToArray();
            await Task.Delay(SampleLength, cancellation);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds * Environment.ProcessorCount;

            var costs = new Dictionary<string, RunningCost>(StringComparer.Ordinal);
            for (var i = 0; i < watched.Count; i++)
            {
                var (program, handle) = watched[i];
                var owners = items.Where(item => Owns(item, program)).ToList();
                if (owners.Count == 0) continue;
                var cpu = Math.Max(0, CpuTime(handle) - before[i]) / elapsed;
                var memory = Memory(handle);
                foreach (var owner in owners)
                {
                    var sum = costs.GetValueOrDefault(owner.Id) ?? new RunningCost(0, 0, 0);
                    costs[owner.Id] = new RunningCost(sum.Processes + 1, sum.MemoryBytes + memory, sum.CpuFraction + cpu);
                }
            }
            return costs;
        }
        finally
        {
            foreach (var (_, handle) in watched) CloseHandle(handle);
        }
    }

    /// <summary>Adds up what Windows recorded each item's programs using at sign-in. Items it didn't record are left out.</summary>
    public static Dictionary<string, SignInCost> AtSignIn(IReadOnlyList<StartupItem> items, IReadOnlyList<SignInProcess> recorded)
    {
        var costs = new Dictionary<string, SignInCost>(StringComparer.Ordinal);
        foreach (var process in recorded)
        {
            // Older records name only the file.
            var owners = Path.IsPathFullyQualified(process.Program)
                ? items.Where(item => Owns(item, process.Program))
                : items.Where(item => item.ProgramPath is { } path && Path.GetFileName(path).Equals(process.Program, StringComparison.OrdinalIgnoreCase));
            foreach (var owner in owners)
            {
                var sum = costs.GetValueOrDefault(owner.Id) ?? new SignInCost(0, 0);
                costs[owner.Id] = new SignInCost(sum.CpuMilliseconds + process.CpuMilliseconds, sum.DiskBytes + process.DiskBytes);
            }
        }
        return costs;
    }

    /// <summary>Handles to this session's processes with their program paths. Ones Tidy can't open are skipped.</summary>
    private static List<(string Program, IntPtr Handle)> Open()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var opened = new List<(string, IntPtr)>();
        var buffer = new StringBuilder(1024);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.SessionId != session || process.Id == Environment.ProcessId) continue;
                var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, process.Id);
                if (handle == IntPtr.Zero) handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, process.Id);
                if (handle == IntPtr.Zero) continue;
                buffer.Clear();
                var size = buffer.Capacity;
                if (QueryFullProcessImageName(handle, 0, buffer, ref size)) opened.Add((buffer.ToString(), handle));
                else CloseHandle(handle);
            }
        }
        return opened;
    }

    /// <summary>Kernel and user time so far, in milliseconds.</summary>
    private static double CpuTime(IntPtr handle) =>
        GetProcessTimes(handle, out _, out _, out var kernel, out var user) ? (kernel + user) / 10_000.0 : 0;

    /// <summary>The private working set, which is what Task Manager's Memory column shows; the whole working set where Windows is too old.</summary>
    private static long Memory(IntPtr handle)
    {
        var counters = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
        if (GetProcessMemoryInfo(handle, ref counters, counters.cb)) return (long)counters.PrivateWorkingSetSize;
        counters.cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS>();
        return GetProcessMemoryInfo(handle, ref counters, counters.cb) ? (long)counters.WorkingSetSize : 0;
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_VM_READ = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS counters, uint size);
}
