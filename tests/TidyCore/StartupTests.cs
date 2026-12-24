using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;
using Tidy.Core.Apps;
using Tidy.Core.Models;
using Tidy.Core.Startup;

namespace Tidy.Core.Tests;

/// <summary>
/// A throwaway registry key standing in for HKCU and HKLM, and two folders standing in for the
/// Startup folders. Tests never read or change the real startup entries.
/// </summary>
public sealed class FakeStartup : IDisposable
{
    private readonly string _key = $@"Software\TidyTests\{Guid.NewGuid():N}";
    public FakeProfile Profile { get; } = new();
    public StartupPlaces Places { get; }

    public FakeStartup()
    {
        var root = Registry.CurrentUser.CreateSubKey(_key);
        Places = new StartupPlaces(
            root.CreateSubKey("user"),
            root.CreateSubKey("machine"),
            root.CreateSubKey("machine32"),
            Directory.CreateDirectory(Path.Combine(Profile.Root, "Startup")).FullName,
            Directory.CreateDirectory(Path.Combine(Profile.Root, "CommonStartup")).FullName);
    }

    public StartupScanner Scanner(string? tasksXml = null) =>
        new(StartupCatalog.Default, AppCatalog.Default) { Places = Places, TasksXml = () => tasksXml, IncludeStoreApps = false };

    /// <summary>An empty program in its own app folder.</summary>
    public string Program(string folder, string file)
    {
        var path = Path.Combine(Profile.Root, "apps", folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }

    public void AddRun(RegistryKey root, string name, string command)
    {
        using var run = root.CreateSubKey(StartupPlaces.RunKey);
        run.SetValue(name, command);
    }

    public void Dispose()
    {
        Places.User.Dispose();
        Places.Machine.Dispose();
        Places.Machine32.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_key, false);
        Profile.Dispose();
    }
}

public sealed class StartupTests : IDisposable
{
    private readonly FakeStartup _fake = new();

    public void Dispose() => _fake.Dispose();

    [Fact]
    public void StartupApprovedReadsTheWayTaskManagerWritesIt()
    {
        Assert.True(StartupApproved.IsEnabled(null));
        Assert.True(StartupApproved.IsEnabled([2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.True(StartupApproved.IsEnabled([6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.False(StartupApproved.IsEnabled([1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.False(StartupApproved.IsEnabled([3, 0, 0, 0, 0x6D, 0x93, 0x6E, 0x81, 0xFD, 0x06, 0xDD, 0x01]));

        var when = new DateTime(2026, 10, 26, 9, 30, 0, DateTimeKind.Utc);
        var off = StartupApproved.Value(false, when);
        Assert.False(StartupApproved.IsEnabled(off));
        Assert.Equal(when, StartupApproved.TurnedOffUtc(off));
        Assert.True(StartupApproved.IsEnabled(StartupApproved.Value(true, when)));
        Assert.Null(StartupApproved.TurnedOffUtc(StartupApproved.Value(true, when)));
    }

    [Fact]
    public void FindsTheProgramACommandStarts()
    {
        var spaced = _fake.Program("Docker Desktop", "Docker Desktop.exe");
        var dll = _fake.Program("Logi", "LogiLDA.dll");

        Assert.Equal(spaced, StartupScanner.ProgramOf($"\"{spaced}\" -silent"));
        Assert.Equal(spaced, StartupScanner.ProgramOf($"{spaced} --hidden"));
        Assert.Equal(dll, StartupScanner.ProgramOf($@"C:\Windows\system32\rundll32.exe {dll},LogiFetch"));
        Assert.Null(StartupScanner.ProgramOf(@"""C:\Nowhere\gone.exe"" -background"));
    }

    [Fact]
    public void ListsRunEntriesAndStartupFolderFilesWithTheirSwitch()
    {
        var steam = _fake.Program("Steam", "steam.exe");
        var tool = _fake.Program("Tool", "tool.exe");
        var helper = _fake.Program("Helper", "helper.exe");
        _fake.AddRun(_fake.Places.User, "Steam", $"\"{steam}\" -silent");
        _fake.AddRun(_fake.Places.Machine32, "Tool", tool);
        using (var approved = _fake.Places.Machine.CreateSubKey($@"{StartupPlaces.ApprovedKey}\Run32"))
        {
            approved.SetValue("Tool", new byte[] { 3, 0, 0, 0, 0x6D, 0x93, 0x6E, 0x81, 0xFD, 0x06, 0xDD, 0x01 });
        }
        File.WriteAllText(Path.Combine(_fake.Places.UserFolder, "helper.cmd"), $"start \"\" \"{helper}\"");
        File.WriteAllText(Path.Combine(_fake.Places.UserFolder, "desktop.ini"), "");

        var items = _fake.Scanner().Scan(TestContext.Current.CancellationToken).ToDictionary(i => i.Id);

        Assert.Equal(["folder:user:helper.cmd", "run:HKCU:Steam", "run:HKLM32:Tool"], items.Keys.Order());
        var steamItem = items["run:HKCU:Steam"];
        Assert.Equal("Steam", steamItem.Name);
        Assert.Equal(SafetyLevel.Safe, steamItem.Safety);
        Assert.True(steamItem.IsEnabled);
        Assert.False(steamItem.ForEveryone);
        Assert.Equal(Path.GetDirectoryName(steam), steamItem.AppFolder);

        var toolItem = items["run:HKLM32:Tool"];
        Assert.False(toolItem.IsEnabled);
        Assert.True(toolItem.ForEveryone);
        Assert.NotNull(toolItem.TurnedOffUtc);
        // Tidy doesn't know it, so it's Check First.
        Assert.Equal(SafetyLevel.CheckFirst, toolItem.Safety);
        Assert.Null(toolItem.Known);

        Assert.NotNull(items["folder:user:helper.cmd"].AddedUtc);
        Assert.Equal("helper", items["folder:user:helper.cmd"].Name);
    }

    [Fact]
    public void AnEntryWhoseProgramIsGoneIsSafeToTurnOff()
    {
        _fake.AddRun(_fake.Places.User, "Old Sync", @"""C:\Program Files\Gone App\sync.exe"" /tray");

        var item = Assert.Single(_fake.Scanner().Scan(TestContext.Current.CancellationToken));

        Assert.True(item.IsProgramMissing);
        Assert.Equal(SafetyLevel.Safe, item.Safety);
        Assert.Equal("Old Sync", item.Name);
        Assert.Null(item.ProgramPath);
    }

    [Fact]
    public void NeverListsWindowsSecurityOrDriversHelpers()
    {
        var security = _fake.Program("Security", "SecurityHealthSystray.exe");
        var touchpad = _fake.Program("Synaptics", "SynTPEnh.exe");
        _fake.AddRun(_fake.Places.Machine, "SecurityHealth", security);
        _fake.AddRun(_fake.Places.Machine, "SynTPEnh", touchpad);

        Assert.Empty(_fake.Scanner().Scan(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TurningOffAndOnUsesTheSwitchNotTheEntry()
    {
        var spotify = _fake.Program("Spotify", "Spotify.exe");
        _fake.AddRun(_fake.Places.User, "Spotify", $"\"{spotify}\" /background");
        var link = Path.Combine(_fake.Places.CommonFolder, "Thing.lnk");
        File.WriteAllBytes(link, []);
        var scanner = _fake.Scanner();
        var now = new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc);

        foreach (var item in scanner.Scan(TestContext.Current.CancellationToken).ToList()) Assert.Null(StartupSwitch.Apply(_fake.Places, item, false, now));

        var off = scanner.Scan(TestContext.Current.CancellationToken).ToDictionary(i => i.Id);
        Assert.False(off["run:HKCU:Spotify"].IsEnabled);
        Assert.Equal(now, off["run:HKCU:Spotify"].TurnedOffUtc);
        Assert.False(off["folder:all:Thing.lnk"].IsEnabled);
        // Nothing was deleted: the entry and the file are where they were.
        using (var run = _fake.Places.User.OpenSubKey(StartupPlaces.RunKey)!) Assert.NotNull(run.GetValue("Spotify"));
        Assert.True(File.Exists(link));

        foreach (var item in off.Values) Assert.Null(StartupSwitch.Apply(_fake.Places, item, true, now));
        Assert.All(scanner.Scan(TestContext.Current.CancellationToken), i => Assert.True(i.IsEnabled));
    }

    [Fact]
    public void StoreAppTasksSwitchWhereSettingsKeepsThem()
    {
        var item = new StartupItem { Id = "store:Contoso.App_abc123:ContosoStartup", Source = StartupSource.StoreApp, Name = "Contoso" };

        Assert.Null(StartupSwitch.Apply(_fake.Places, item, false, DateTime.UtcNow));
        using (var key = _fake.Places.User.OpenSubKey($@"{StartupPlaces.StoreTasksKey}\Contoso.App_abc123\ContosoStartup")!) Assert.Equal(1, key.GetValue("State"));
        Assert.Null(StartupSwitch.Apply(_fake.Places, item, true, DateTime.UtcNow));
        using (var key = _fake.Places.User.OpenSubKey($@"{StartupPlaces.StoreTasksKey}\Contoso.App_abc123\ContosoStartup")!) Assert.Equal(2, key.GetValue("State"));
    }

    [Fact]
    public void ReadsStartupTasksFromAPackageManifest()
    {
        var manifest = XDocument.Parse("""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5" xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10">
              <Applications>
                <Application Id="App" Executable="app\Contoso.exe">
                  <Extensions>
                    <uap5:Extension Category="windows.startupTask">
                      <uap5:StartupTask TaskId="ContosoStartup" Enabled="false" DisplayName="Contoso" />
                    </uap5:Extension>
                    <desktop:Extension Category="windows.startupTask" Executable="helper\Agent.exe" EntryPoint="Windows.FullTrustApplication">
                      <desktop:StartupTask TaskId="AgentTask" Enabled="true" DisplayName="Agent" />
                    </desktop:Extension>
                    <uap5:Extension Category="windows.appExecutionAlias" />
                  </Extensions>
                </Application>
              </Applications>
            </Package>
            """);

        Assert.Equal(
        [
            new StartupScanner.ManifestTask("ContosoStartup", false, @"app\Contoso.exe"),
            new StartupScanner.ManifestTask("AgentTask", true, @"helper\Agent.exe"),
        ], StartupScanner.StartupTasks(manifest));
    }

    [Fact]
    public void ListsTasksThatRunWhenYouSignIn()
    {
        using var me = WindowsIdentity.GetCurrent();
        var updater = _fake.Program("Contoso", "updater.exe");
        var xml = $"""

            <Tasks>
            <!-- \ContosoLogon -->
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Date>2026-03-01T10:00:00</Date><Author>Contoso</Author></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><GroupId>S-1-5-32-545</GroupId></Principal></Principals>
              <Settings><Enabled>false</Enabled></Settings>
              <Actions Context="Author"><Exec><Command>{updater}</Command><Arguments>--quiet</Arguments></Exec></Actions>
            </Task>
            <!-- \Mine\AtMyLogon -->
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><UserId>{me.Name}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{me.User!.Value}</UserId></Principal></Principals>
              <Actions Context="Author"><Exec><Command>"{updater}"</Command></Exec></Actions>
            </Task>
            <!-- \SomeoneElse -->
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><UserId>OTHERPC\someone</UserId></LogonTrigger></Triggers>
              <Actions Context="Author"><Exec><Command>{updater}</Command></Exec></Actions>
            </Task>
            <!-- \TriggerOff -->
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><Enabled>false</Enabled></LogonTrigger></Triggers>
              <Actions Context="Author"><Exec><Command>{updater}</Command></Exec></Actions>
            </Task>
            <!-- \Daily -->
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><CalendarTrigger /></Triggers>
              <Actions Context="Author"><Exec><Command>{updater}</Command></Exec></Actions>
            </Task>
            <!-- \Microsoft\Windows\Windows Defender\Logon -->
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger /></Triggers>
              <Actions Context="Author"><Exec><Command>{updater}</Command></Exec></Actions>
            </Task>
            </Tasks>
            """;

        var items = _fake.Scanner(xml).Scan(TestContext.Current.CancellationToken).ToDictionary(i => i.Id);

        Assert.Equal([@"task:\ContosoLogon", @"task:\Mine\AtMyLogon"], items.Keys.Order());
        // A script run through a Windows host is the app's own entry, not part of Windows.
        var script = _fake.Scanner(xml.Replace(updater, Path.Combine(Environment.SystemDirectory, "cmd.exe"), StringComparison.Ordinal)).Scan(TestContext.Current.CancellationToken)
            .Single(i => i.Id == @"task:\ContosoLogon");
        // Named after the task, not "Windows Command Processor".
        Assert.Equal("ContosoLogon", script.Name);
        Assert.Equal("Contoso", script.Publisher);
        var everyone = items[@"task:\ContosoLogon"];
        Assert.False(everyone.IsEnabled);
        Assert.True(everyone.ForEveryone);
        Assert.Equal(updater, everyone.ProgramPath);
        Assert.Equal("Contoso", everyone.Publisher);
        Assert.Equal(new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Local).ToUniversalTime(), everyone.AddedUtc);
        var mine = items[@"task:\Mine\AtMyLogon"];
        Assert.True(mine.IsEnabled);
        Assert.False(mine.ForEveryone);
        Assert.Equal("AtMyLogon", mine.Name);
    }

    [Fact]
    public void ReadsWhatWindowsRecordedAtSignIn()
    {
        var records = SignInRecords.Parse(XDocument.Parse("""
            <StartupData IntervalStartMs="14993" IntervalEndMs="104993">
              <Process Name="C:\Program Files\Steam\steam.exe" PID="100" StartedInTraceSec="27.9">
                <StartTime>2026/10/26:04:07:26.7523978</StartTime>
                <CommandLine><![CDATA["C:\Program Files\Steam\steam.exe" -silent]]></CommandLine>
                <DiskUsage Units="bytes">40000000</DiskUsage>
                <CpuUsage Units="us">1200000</CpuUsage>
                <ParentName>explorer.exe</ParentName>
              </Process>
              <Process Name="C:\Program Files\Steam\bin\steamwebhelper.exe" PID="101">
                <DiskUsage Units="bytes">1000</DiskUsage>
                <CpuUsage Units="us">300000</CpuUsage>
              </Process>
              <Process Name="Spotify.exe" PID="102"><CpuUsage Units="ms">50</CpuUsage></Process>
              <Process Name="odd.exe" PID="104"><CpuUsage Units="ticks">99</CpuUsage><DiskUsage Units="blocks">7</DiskUsage></Process>
              <Process Name="idle.exe" PID="103"><CpuUsage Units="us">0</CpuUsage><DiskUsage Units="bytes">0</DiskUsage></Process>
            </StartupData>
            """));

        Assert.Equal(3, records.Count);
        StartupItem steam = new() { Id = "steam", Source = StartupSource.Registry, Name = "Steam", ProgramPath = @"C:\Program Files\Steam\steam.exe", AppFolder = @"C:\Program Files\Steam" };
        StartupItem spotify = new() { Id = "spotify", Source = StartupSource.Registry, Name = "Spotify", ProgramPath = @"C:\Users\a\AppData\Roaming\Spotify\Spotify.exe" };
        StartupItem other = new() { Id = "other", Source = StartupSource.Registry, Name = "Other", ProgramPath = @"C:\Other\other.exe" };

        var costs = StartupCost.AtSignIn([steam, spotify, other], records);

        Assert.Equal(new SignInCost(1500, 40_001_000), costs["steam"]);
        Assert.Equal(new SignInCost(50, 0), costs["spotify"]);
        Assert.False(costs.ContainsKey("other"));
    }

    [Fact]
    public async Task MeasuresWhatARunningProgramUses()
    {
        // The sampler skips Tidy's own process, so start a program to watch. A script host like cmd.exe wouldn't count.
        var program = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, "-n 8 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        StartupItem cmd = new() { Id = "cmd", Source = StartupSource.Registry, Name = "Ping", ProgramPath = program };
        StartupItem absent = new() { Id = "absent", Source = StartupSource.Registry, Name = "Absent", ProgramPath = @"C:\Nowhere\absent.exe" };
        try
        {
            var costs = await StartupCost.SampleAsync([cmd, absent], TestContext.Current.CancellationToken);

            Assert.True(costs["cmd"].Processes >= 1);
            Assert.True(costs["cmd"].MemoryBytes > 0);
            Assert.InRange(costs["cmd"].CpuFraction, 0, 1);
            Assert.False(costs.ContainsKey("absent"));
        }
        finally
        {
            child.Kill();
        }
    }

    [Fact]
    public void EveryKnownEntryHasATierAndIsNotAlsoNeverOffered()
    {
        var catalog = StartupCatalog.Default;
        foreach (var entry in catalog.Known)
        {
            _ = entry.Safety;
            Assert.NotEmpty(entry.Explanation);
            Assert.DoesNotContain(entry.Match, m => catalog.Never.Contains(m, StringComparer.OrdinalIgnoreCase));
        }
    }
}
