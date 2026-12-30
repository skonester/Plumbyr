// Checks the cleanup rules and the scanner that runs them. Rule checks only read the rule
// files; scanner checks work in a temporary fixture folder. Nothing on this PC is cleaned.
// Pass --this-pc to also list which developer caches exist here (read-only).
open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Headless
open Avalonia.Interactivity
open Avalonia.Media
open Avalonia.VisualTree
open Avalonia.Threading
open Synthora.Controls
open WindowsCleaner

let check condition message = if not condition then failwith message

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let rulesDir = Path.Combine(repo, "win32rules")
let devFile = Path.Combine(rulesDir, "devtools.json")

let profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
let local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
let roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)

let segments (path: string) = path.TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries)

let globMatch (pattern: string) (name: string) =
    let regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$"
    Regex.IsMatch(name, regex, RegexOptions.IgnoreCase)

/// Whether a rule path reaches everything under `inner`: the same folder or one above it.
/// Either side may hold wildcards, which match any name in their place.
let covers (outer: string) (inner: string) =
    let o, i = segments outer, segments inner
    o.Length <= i.Length
    && Array.forall2 (fun a b -> globMatch a b || globMatch b a) o (Array.truncate o.Length i)

let ruleFiles () =
    let files = Directory.GetFiles(rulesDir, "*.json") |> Array.sort
    check (files |> Array.exists (fun f -> Path.GetFileName f = "devtools.json")) "win32rules/devtools.json is missing"
    for file in files do
        // RuleLoader reports a broken file only in the log, so parse it strictly first.
        use _ = JsonDocument.Parse(File.ReadAllText file)
        let name = Path.GetFileName file
        let targets = RuleLoader.loadRulesFromFile file
        // misc.json only lists protected event logs.
        if name <> "misc.json" then check (not targets.IsEmpty) (sprintf "%s yields no cleanup targets" name)
    // A mistyped safety flag must reject the file, not read as "not set".
    let broken = Path.GetTempFileName()
    try
        let load (flag: string) =
            File.WriteAllText(broken, sprintf """{ "type": "system", "safari": null, "cleanTargets": [ { "path": "C:/x", "needsAdmin": null, "checkFirst": %s } ] }""" flag)
            RuleLoader.loadRulesFromFile broken
        check ((load "true") |> List.map (fun t -> t.CheckFirst, t.NeedsAdmin) = [ true, false ]) "A valid rule with nulls didn't load"
        check (load "\"true\"").IsEmpty "A mistyped Check first setting was ignored"
    finally File.Delete broken
    let embedded = AppFiles.get "win32rules/devtools.json"
    check (File.ReadAllBytes embedded = File.ReadAllBytes devFile) "The embedded devtools.json differs from win32rules/devtools.json"
    printfn "PASS: every rule file parses and loads, and devtools.json is embedded in the app."

/// Every browser profile's cache is found when scanning, wherever the browser keeps it, and
/// nothing else in the profile is.
let browserRules () =
    let fixture = Path.Combine(Path.GetTempPath(), "plumbyr-browsers-" + Guid.NewGuid().ToString("N"))
    let write (relative: string) =
        let path = Path.Combine(fixture, relative)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, "x")
        path
    let toFixture (target: CleanTarget) =
        let path = if target.Path.StartsWith(local, StringComparison.OrdinalIgnoreCase) then @"Local" + target.Path.Substring local.Length
                   else @"Roaming" + target.Path.Substring roaming.Length
        { target with Path = Path.Combine(fixture, path) }
    let load file = RuleLoader.loadRulesFromFile (Path.Combine(rulesDir, file)) |> List.map toFixture
    let paths name targets = targets |> List.filter (fun t -> t.Name = name)
    try
        let browsers, databases = load "browsers.json", load "databases.json"
        let caches =
            [ @"Local\Google\Chrome\User Data\Default\Cache\Cache_Data\a"
              @"Local\Google\Chrome\User Data\Profile 1\Code Cache\js\a"
              @"Local\Google\Chrome\User Data\Profile 12\GPUCache\a"
              @"Roaming\Opera Software\Opera Stable\Code Cache\a"
              @"Local\Opera Software\Opera Stable\Cache\Cache_Data\a"
              @"Local\Opera Software\Opera GX Stable\Default\Cache\Cache_Data\a"
              @"Local\Mozilla\Firefox\Profiles\abc.work\cache2\entries\a" ] |> List.map write
        let kept =
            [ @"Local\Google\Chrome\User Data\Profile 1\History"
              @"Local\Google\Chrome\User Data\Profile 1\Login Data"
              @"Local\Google\Chrome\User Data\Profile 1\Extensions\a"
              @"Roaming\Opera Software\Opera Stable\Default\Bookmarks" ] |> List.map write
        let engine = ScanEngine()
        let count name = engine.AnalyzeTargets(paths name browsers) |> List.sumBy (fun r -> r.FileCount)
        check (List.map count [ "chrome Cache"; "opera Cache"; "operaGX Cache"; "Firefox Cache" ] = [ 3; 2; 1; 1 ]) "A browser profile's cache was missed"
        engine.CleanTargets browsers
        check (caches |> List.forall (File.Exists >> not)) "A browser cache wasn't cleaned"
        check (kept |> List.forall File.Exists) "Cleaning caches deleted profile data"
        let history = write @"Roaming\Opera Software\Opera Stable\Default\History"
        engine.CleanTargets (paths "Opera Databases" databases)
        check (not (File.Exists history) && List.forall File.Exists kept) "Opera's privacy rule missed its history or took too much"
    finally
        if Directory.Exists fixture then Directory.Delete(fixture, true)
    printfn "PASS: caches of every Chromium, Opera and Firefox profile are found while scanning, and profile data is kept."

let cleaningHistory () =
    let path = Path.GetTempFileName()
    let session bytes = { Timestamp = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local); BytesFreed = bytes; FilesDeleted = 2; FoldersDeleted = 3; Errors = 0; Warnings = 1 }
    let reload () =
        let history = CleaningHistory()
        history.Initialize path
        history
    let total () = let stats = (reload ()).GetStatsOverall() in stats.SessionCount, stats.TotalBytesFreed
    try
        let first = reload ()
        first.SaveSession(session 10uL)
        check (total () = (1, 10uL) && (reload ()).GetRecentSessions 1 = [ session 10uL ]) "A saved cleanup didn't load again"
        // A damaged line in the middle and an unfinished one at the end cost only themselves.
        File.AppendAllText(path, "garbage|1|2|3|4|5\r\n9223372036854775807|x|0|0|0|0\r\n12345|67")
        (reload ()).SaveSession(session 20uL)
        check (total () = (2, 30uL)) "A damaged line lost other cleanups"
        // Two Plumbyrs that both loaded earlier keep each other's cleanups.
        let a, b = reload (), reload ()
        a.SaveSession(session 100uL)
        b.SaveSession(session 200uL)
        check (total () = (4, 330uL)) "One Plumbyr overwrote the other's cleanups"
        System.Threading.Tasks.Parallel.For(0, 50, fun _ -> a.SaveSession(session 1uL)) |> ignore
        check (total () = (54, 380uL)) "Cleanups saved at the same time were lost"
        use locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
        a.SaveSession(session 1uL)
        locked.Dispose()
        check (total () = (54, 380uL)) "A locked file damaged the history"
    finally File.Delete path
    printfn "PASS: cleanup history survives damaged lines, a second Plumbyr, simultaneous saves and a locked file."

let payloads () =
    let build = typeof<App>.Assembly.ManifestModule.ModuleVersionId.ToString("N")
    let runtime = Path.Combine(AppFiles.dataDirectory(), "runtime", build)
    let rule = AppFiles.get "win32rules/devtools.json"
    check (rule.StartsWith(runtime + @"\", StringComparison.OrdinalIgnoreCase)) "A payload was unpacked outside its build's folder"
    let missing = try AppFiles.get "win32rules/none.json" |> ignore; false with _ -> true
    check missing "A missing payload didn't fail"
    use icon = AppFiles.openRead "Assets/icon.png"
    check (icon.Length > 0L) "The icon can't be read from the app"

    let root = Path.Combine(Path.GetTempPath(), "plumbyr-runtime-" + Guid.NewGuid().ToString("N"))
    let folder name =
        let path = Path.Combine(root, name)
        Directory.CreateDirectory(Path.Combine(path, "Kudu")) |> ignore
        File.WriteAllText(Path.Combine(path, "Kudu", "node.exe"), "x")
        path
    let newBuild () = folder (Guid.NewGuid().ToString("N"))
    let intact path = File.Exists(Path.Combine(path, "Kudu", "node.exe"))
    try
        let current, unmarked, used, finished, other = newBuild(), newBuild(), newBuild(), newBuild(), folder "keep-me"
        (AppFiles.holdRuntime finished).Dispose()
        let hold = AppFiles.holdRuntime used
        use alsoHeld = AppFiles.holdRuntime used
        hold.Dispose()
        let prune = AppFiles.pruneRuntimes root (Path.GetFileName current)
        check (prune true = (1, 1)) "Pruning beside another Plumbyr removed the wrong folders"
        check (not (Directory.Exists finished) && List.forall intact [ current; unmarked; used; other ]) "Pruning beside another Plumbyr touched a folder it should keep"
        check (prune false = (1, 1)) "Pruning removed the wrong folders"
        check (not (Directory.Exists unmarked) && List.forall intact [ current; used; other ]) "Pruning touched a folder it should keep"
        alsoHeld.Dispose()
        check (prune false = (1, 0) && not (Directory.Exists used)) "A folder no longer in use was kept"
        check (AppFiles.pruneRuntimes (Path.Combine(root, "none")) "" false = (0, 0)) "Pruning failed without a runtime folder"
    finally Directory.Delete(root, true)
    printfn "PASS: bundled files unpack on demand, and only unused folders of other builds are removed."

let systemInfo () =
    let timer = Stopwatch.StartNew()
    let info = SystemInfo.getSummary()
    let elapsed = timer.ElapsedMilliseconds
    check (info.OS.StartsWith("Windows", StringComparison.Ordinal) && info.OS.Contains(string Environment.OSVersion.Version.Build)) ("Unexpected Windows name: " + info.OS)
    check (Environment.OSVersion.Version.Build < 22000 || not (info.OS.Contains "Windows 10")) "Windows 11 is reported as Windows 10"
    check (info.Memory <> "Unknown" && info.Processor <> "Unknown") "The summary lacks memory or processor"
    let report = SystemInfo.formatDiagnosticsReport()
    for section in [ "OPERATING SYSTEM"; "HARDWARE"; "STORAGE" ] do check (List.contains section report) (section + " is missing from diagnostics")
    printfn "PASS: the system summary took %d ms and the full diagnostics report still has every section." elapsed

let devRules (all: CleanTarget list) =
    let dev = RuleLoader.loadRulesFromFile devFile
    let groups = dev |> List.groupBy (fun t -> t.Name)
    check (dev |> List.forall (fun t -> t.Category = DevelopmentTools)) "A developer rule landed outside Developer tools"
    check (groups.Length = 38) (sprintf "Expected 38 developer cache groups, found %d" groups.Length)
    check (groups |> List.forall (fun (_, ts) -> ts |> List.forall (fun t -> t.CheckFirst = ts.Head.CheckFirst && t.CloseFirst = ts.Head.CloseFirst)))
        "Every path of a group must share its Check first and Close first settings"

    // Tidy's dev-tools catalog, every entry of it.
    let tidy =
        [ "npm Package Cache"; "pnpm Package Store"; "Yarn Package Cache"; "Bun Package Cache"; "Deno Module Cache"
          "Corepack Cache"; "Electron Download Cache"; "NuGet HTTP Cache"; "NuGet Package Cache"; "Gradle Dependency Cache"
          "Maven Package Cache"; "Ivy Dependency Cache"; "Android Build Cache"; "Rust Package Cache"; "Go Build and Module Cache"
          "pip Package Cache"; "uv Package Cache"; "Poetry Package Cache"; "Conda Package Cache"; "pre-commit Environments"
          "Composer Cache"; "vcpkg Binary Cache"; "Scoop Download Cache"; "Terraform Plugin Cache"; "Playwright Browsers"
          "Puppeteer Browsers"; "Cypress Test Binaries"; "Visual Studio Code Cache"; "Cursor Cache"; "JetBrains IDE Caches"
          "Visual Studio Component Cache" ]
    check (tidy.Length = 31) "The list of Tidy's entries is off"
    for name in tidy do check (groups |> List.exists (fun (g, _) -> g = name)) (sprintf "Tidy's %s is missing" name)

    let checkFirst = groups |> List.filter (fun (_, ts) -> ts.Head.CheckFirst) |> List.map fst |> set
    let expectedCheckFirst =
        set [ "NuGet Package Cache"; "Gradle Dependency Cache"; "Maven Package Cache"; "Ivy Dependency Cache"
              "Conda Package Cache"; "Playwright Browsers"; "Puppeteer Browsers"; "Cypress Test Binaries"
              "JetBrains IDE Caches"; "Android Studio Caches" ]
    check (checkFirst = expectedCheckFirst) (sprintf "Check first groups differ: %A" (Set.difference checkFirst expectedCheckFirst + Set.difference expectedCheckFirst checkFirst))

    let closeFirst = groups |> List.choose (fun (name, ts) -> ts.Head.CloseFirst |> Option.map (fun c -> name, c.App)) |> Map.ofList
    let expectedCloseFirst =
        Map.ofList [ "Visual Studio Code Cache", "Visual Studio Code"; "Cursor Cache", "Cursor"; "Windsurf Cache", "Windsurf"
                     "JetBrains IDE Caches", "a JetBrains IDE"; "Android Studio Caches", "Android Studio"
                     "Visual Studio Component Cache", "Visual Studio"; "Sublime Text Cache", "Sublime Text" ]
    check (closeFirst = expectedCloseFirst) (sprintf "Close first groups differ: %A" closeFirst)

    // What a page ticks for the user: never privacy data, never a Check first group.
    for t in all do
        check (CleanTargets.selectedByDefault t = (t.Category <> PrivacyData && not t.CheckFirst)) (sprintf "%s is selected wrongly by default" t.Name)
    check (dev |> List.exists CleanTargets.selectedByDefault && all |> List.exists (fun t -> t.Category = PrivacyData)) "The default-selection check saw nothing to check"
    printfn "PASS: Developer tools has all 31 of Tidy's caches plus 7 of Plumbyr's; 10 are Check first and never preselected, 7 wait for their app to close."
    dev

let systemRules (all: CleanTarget list) =
    let system = all |> List.filter (fun t -> t.SourceFile = "system.json")
    let named name = all |> List.filter (fun t -> t.Name = name)
    let expected =
        set [ "Prefetch Data"; "Windows Update Cache"; "Minidump Files"; "Installer Patch Cache"
              "Event Log Archives"; "Previous Windows Installation"; "Kernel Live Dump Files" ]
    let actual = system |> List.filter (fun t -> t.CheckFirst) |> List.map (fun t -> t.Name) |> set
    check (actual = expected) (sprintf "System Check first groups differ: %A" actual)
    check (named "Spotify" |> List.forall (fun t -> t.CheckFirst) && not (named "Spotify").IsEmpty) "Spotify's offline downloads are selected by default"
    check ((named "Telegram").Head.CloseFirst |> Option.exists (fun c -> c.Processes = ["Telegram"])) "Telegram's cache doesn't wait for Telegram to close"
    let systemDrive = Path.GetPathRoot(Environment.SystemDirectory)
    check ((named "Previous Windows Installation").Head.Path = Path.Combine(systemDrive, "Windows.old")) "Windows.old isn't looked for on the system drive"
    check ((named "Java Runtime Cache").Head.Path.EndsWith(@"LocalLow\Sun\Java\Deployment\cache", StringComparison.OrdinalIgnoreCase)) "LocalLow wasn't resolved"
    for t in all do check (not (t.Path.Contains("${"))) (sprintf "%s has an unexpanded folder token: %s" t.Name t.Path)
    let unity = all |> List.filter (fun t -> t.Path.EndsWith(@"\Unity\cache", StringComparison.OrdinalIgnoreCase))
    check (unity.Length = 1) "Unity's cache should belong to one group"

    let keep = [ "Security.evtx"; "system.EVTX"; "Microsoft-Windows-Windows Defender%4Operational.evtx"
                 "Microsoft-Windows-Windows Defender%4WHC.evtx"; "Microsoft-Windows-Sysmon%4Operational.evtx"
                 "Archive-Security-2026-01-31-10-20-30-123.evtx" ]
    for name in keep do check (CleanTargets.isProtectedEventLog name) (sprintf "%s isn't protected" name)
    for name in [ "Microsoft-Windows-Store%4Operational.evtx"; "Security.txt"; "MySecurity.evtx" ] do
        check (not (CleanTargets.isProtectedEventLog name)) (sprintf "%s shouldn't be protected" name)
    printfn "PASS: system rules with recovery data are Check first, paths follow the system drive, and key event logs and their archives are protected."

let devPathsAreSafe (dev: CleanTarget list) (all: CleanTarget list) =
    // Settings, credentials, environments and installed tools that sit next to the caches.
    let keep =
        [ profile; local; roaming
          Path.Combine(profile, ".cargo"); Path.Combine(profile, ".cargo", "bin")
          Path.Combine(profile, ".android"); Path.Combine(profile, ".android", "avd"); Path.Combine(profile, ".android", "adbkey"); Path.Combine(profile, ".android", "debug.keystore")
          Path.Combine(profile, ".gem"); Path.Combine(profile, ".gem", "credentials"); Path.Combine(profile, ".gem", "ruby", "3.3.0", "gems")
          Path.Combine(profile, ".aws"); Path.Combine(profile, ".aws", "credentials"); Path.Combine(profile, ".aws", "config"); Path.Combine(profile, ".aws", "sso", "cache")
          Path.Combine(profile, "go"); Path.Combine(profile, "go", "bin"); Path.Combine(profile, "go", "pkg", "mod", "github.com")
          Path.Combine(profile, "scoop"); Path.Combine(profile, "scoop", "apps"); Path.Combine(profile, "scoop", "persist")
          Path.Combine(profile, ".nuget"); Path.Combine(profile, ".gradle"); Path.Combine(profile, ".gradle", "gradle.properties")
          Path.Combine(profile, ".m2"); Path.Combine(profile, ".m2", "settings.xml"); Path.Combine(profile, ".ivy2")
          Path.Combine(profile, ".cache"); Path.Combine(profile, ".bun", "bin"); Path.Combine(profile, ".conda", "environments.txt")
          Path.Combine(profile, "miniconda3", "envs"); Path.Combine(profile, "anaconda3", "envs"); Path.Combine(profile, "miniforge3", "envs")
          Path.Combine(local, "deno", "location_data"); Path.Combine(local, "pnpm"); Path.Combine(local, "Yarn", "Data")
          Path.Combine(local, "uv", "python"); Path.Combine(local, "pypoetry", "Cache", "virtualenvs"); Path.Combine(local, "node")
          Path.Combine(local, "JetBrains"); Path.Combine(local, "JetBrains", "IntelliJIdea2025.3", "LocalHistory"); Path.Combine(local, "JetBrains", "Toolbox", "apps")
          Path.Combine(local, "Google"); Path.Combine(local, "Google", "AndroidStudio2025.2", "LocalHistory"); Path.Combine(local, "Android", "Sdk")
          Path.Combine(local, "Microsoft", "VisualStudio"); Path.Combine(local, "Microsoft", "VisualStudio", "17.0_1a2b3c4d", "Extensions")
          Path.Combine(local, "Sublime Text"); Path.Combine(local, "vcpkg")
          Path.Combine(roaming, "Code", "User"); Path.Combine(roaming, "Code", "User", "globalStorage"); Path.Combine(roaming, "Cursor", "User"); Path.Combine(roaming, "Windsurf", "User")
          Path.Combine(roaming, "Composer"); Path.Combine(roaming, "terraform.d"); Path.Combine(roaming, "NuGet", "NuGet.Config")
          Path.Combine(roaming, "gcloud", "configurations"); Path.Combine(roaming, "gcloud", "credentials.db"); Path.Combine(roaming, "Sublime Text", "Packages") ]
    for t in dev do
        check (not (t.Path.Contains("${"))) (sprintf "%s has an unexpanded folder token: %s" t.Name t.Path)
        check (covers profile t.Path && not (covers t.Path profile)) (sprintf "%s reaches outside your user folder: %s" t.Name t.Path)
        for kept in keep do
            check (not (covers t.Path kept)) (sprintf "%s would delete %s" t.Name kept)

    // No rule path sits inside another, in this file or any other: the overlap would be
    // measured twice and cleaned by whichever group runs first.
    for a in dev do
        for b in all do
            let same = a.Name = b.Name && a.SourceFile = b.SourceFile && a.Path = b.Path
            if not same then
                check (not (covers a.Path b.Path || covers b.Path a.Path))
                    (sprintf "%s (%s) overlaps %s (%s, %s)" a.Name a.Path b.Name b.Path b.SourceFile)
    printfn "PASS: every developer cache path stays in your user folder, overlaps no other rule, and can't reach %d kept settings, credential, environment and tool folders." keep.Length

let target name path checkFirst closeFirst =
    { Name = name; Path = path; IsRecursive = true; DeleteFolder = true; Category = DevelopmentTools
      EstimatedSize = ""; Description = ""; NeedsAdmin = false; SourceFile = "smoke.json"
      CheckFirst = checkFirst; CloseFirst = closeFirst }

let scannerFixtures () =
    let fixture = Path.Combine(Path.GetTempPath(), "plumbyr-cleanup-smoke-" + Guid.NewGuid().ToString("N"))
    let write (relative: string) (bytes: int) =
        let path = Path.Combine(fixture, relative)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllBytes(path, Array.zeroCreate bytes)
        path
    let junctions = ResizeArray<string>()
    let junction (link: string) (destination: string) =
        Directory.CreateDirectory(Path.GetDirectoryName link) |> ignore
        junctions.Add link
        let psi = ProcessStartInfo("cmd.exe", sprintf "/c mklink /J \"%s\" \"%s\"" link destination)
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        use proc = Process.Start psi
        proc.WaitForExit()
        check (proc.ExitCode = 0 && Directory.Exists link) (sprintf "Could not create the fixture junction %s" link)
    let isLink (path: string) = File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
    try
        let engine = ScanEngine()
        let messages = ResizeArray<string>()
        engine.OnFileProcessed.Add(fun message -> lock messages (fun () -> messages.Add message))

        // A wildcard in the middle of a path finds each IDE's caches and only those.
        let idea = write @"Local\JetBrains\IntelliJIdea2025.3\caches\content.dat" 1000
        let rider = write @"Local\JetBrains\Rider2025.3\caches\records.dat" 500
        let settings = write @"Local\JetBrains\IntelliJIdea2025.3\options\editor.xml" 10
        let ide = target "JetBrains IDE Caches" (Path.Combine(fixture, @"Local\JetBrains\*\caches")) true None
        let measured = engine.AnalyzeTargets [ide] |> List.head
        check (measured.Exists && measured.EstimatedBytes = 1500uL && measured.FileCount = 2) (sprintf "Wildcard caches measured wrong: %A" measured)
        engine.CleanTargets [ide]
        check (not (File.Exists idea) && not (File.Exists rider)) "Wildcard caches weren't cleaned"
        check (File.Exists settings) "An IDE's settings next to its caches were deleted"
        check (not (Directory.Exists(Path.Combine(fixture, @"Local\JetBrains\IntelliJIdea2025.3\caches")))) "An emptied cache folder should go too"

        // A cache moved to another drive with a junction is emptied, and the junction stays.
        let relocated = Path.Combine(fixture, @"D\nuget-packages")
        let package = write @"D\nuget-packages\newtonsoft.json\13.0.3\lib\Newtonsoft.Json.dll" 2000
        let packages = Path.Combine(fixture, @"Home\.nuget\packages")
        junction packages relocated
        let nuget = target "NuGet Package Cache" packages true None
        check ((engine.AnalyzeTargets [nuget] |> List.head).EstimatedBytes = 2000uL) "A cache behind a junction wasn't measured"
        engine.CleanTargets [nuget]
        check (not (File.Exists package)) "A cache behind a junction wasn't emptied"
        check (Directory.Exists packages && isLink packages && Directory.Exists relocated) "Cleaning removed the junction that moved the cache"

        // A link inside a cache is neither measured nor followed.
        let project = write @"Projects\app\src\main.rs" 300
        let registry = Path.Combine(fixture, @"Home\.cargo\registry")
        let crate = write @"Home\.cargo\registry\cache\serde-1.0.crate" 400
        junction (Path.Combine(registry, "linked-project")) (Path.Combine(fixture, @"Projects\app"))
        let cargo = target "Rust Package Cache" registry false None
        check ((engine.AnalyzeTargets [cargo] |> List.head).EstimatedBytes = 400uL) "A link inside a cache was measured through"
        engine.CleanTargets [cargo]
        check (not (File.Exists crate)) "The cache around a link wasn't cleaned"
        check (File.Exists project) "A link inside a cache was followed and what it points to was deleted"

        // A group waits for its app: skipped while it runs, reported once for all its paths.
        let editor = write @"Roaming\Code\Cache\data_0" 100
        let editorLogs = write @"Roaming\Code\logs\main.log" 100
        let me = Process.GetCurrentProcess().ProcessName
        let openEditor = Some { App = "Visual Studio Code"; Processes = [ "plumbyr-no-such-process"; me ] }
        let vscode path = target "Visual Studio Code Cache" (Path.Combine(fixture, path)) false openEditor
        messages.Clear()
        engine.CleanTargets [vscode @"Roaming\Code\Cache"; vscode @"Roaming\Code\logs"]
        check (File.Exists editor && File.Exists editorLogs) "A cache was cleaned while its app was open"
        let skips = messages |> Seq.filter (fun m -> m.StartsWith("SKIP (OPEN): Visual Studio Code Cache", StringComparison.Ordinal)) |> Seq.length
        check (skips = 1 && engine.GetStats().Warnings = 1) (sprintf "An open app should be reported once per group, not %d times" skips)
        let closedEditor = Some { App = "Visual Studio Code"; Processes = [ "plumbyr-no-such-process" ] }
        engine.CleanTargets [ { vscode @"Roaming\Code\Cache" with CloseFirst = closedEditor } ]
        check (not (File.Exists editor)) "A cache wasn't cleaned once its app was closed"

        // One unreadable folder doesn't hide or stop the cleanup of everything around it.
        let readable = write @"Mixed\a\one.log" 700
        let denied = write @"Mixed\b\two.log" 50
        let deniedFolder = Path.GetDirectoryName denied
        let icacls (arguments: string) =
            use proc = Process.Start(ProcessStartInfo("icacls.exe", sprintf "\"%s\" %s" deniedFolder arguments, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true))
            proc.StandardOutput.ReadToEnd() |> ignore
            proc.WaitForExit()
            check (proc.ExitCode = 0) "Could not change the fixture folder's permissions"
        icacls "/deny *S-1-1-0:(RD)"
        try
            let mixed = target "Mixed" (Path.Combine(fixture, "Mixed")) false None
            let result = engine.AnalyzeTargets [mixed] |> List.head
            check (result.EstimatedBytes = 700uL && result.FileCount = 1 && result.Error.IsSome) (sprintf "An unreadable folder hid the rest: %A" result)
            engine.CleanTargets [mixed]
            check (not (File.Exists readable) && engine.GetStats().Errors = 1) "An unreadable folder stopped the cleanup or wasn't counted"
        finally icacls "/remove:d *S-1-1-0"
        check (File.Exists denied) "A file in an unreadable folder was deleted"

        // Protected event logs stay; names that only mention a protected component don't count.
        let security = write @"Logs\Security.evtx" 10
        let archived = write @"Logs\Archive-Security-2026-01-31-10-20-30-123.evtx" 10
        let store = write @"Logs\Microsoft-Windows-Store%4Operational.evtx" 20
        let medic = write @"Logs\waasmedic\waasmedic.etl" 10
        let mention = write @"Logs\My Windows Defender notes.log" 30
        let logs = target "Event Log Archives" (Path.Combine(fixture, "Logs")) true None
        check ((engine.AnalyzeTargets [logs] |> List.head).EstimatedBytes = 50uL) "Protected logs were counted as reclaimable"
        engine.CleanTargets [logs]
        check (File.Exists security && File.Exists archived && File.Exists medic) "A protected log was deleted"
        check (not (File.Exists store) && not (File.Exists mention)) "An unprotected log was kept"

        // A wildcard doesn't step through a link, and a cancelled cleanup deletes nothing more.
        let elsewhere = write @"Elsewhere\caches\keep.dat" 10
        junction (Path.Combine(fixture, @"Local\JetBrains\Linked")) (Path.Combine(fixture, "Elsewhere"))
        engine.CleanTargets [ide]
        check (File.Exists elsewhere) "A wildcard followed a link"
        let pending = write @"Pending\file.tmp" 10
        use cts = new CancellationTokenSource()
        cts.Cancel()
        engine.CleanTargets([ target "Pending" (Path.Combine(fixture, "Pending")) false None ], cts.Token)
        check (File.Exists pending && engine.GetStats().FilesDeleted = 0) "A cancelled cleanup kept deleting"
        printfn "PASS: the scanner reads around folders it can't open, keeps protected event logs, and stops when cancelled."
        printfn "PASS: the scanner finds wildcard caches only, keeps a junction that moved a cache, never follows a link inside one, and skips a group while its app is open."
    finally
        // A junction first, by itself: a recursive delete also tries to unmount it as a volume
        // mount point, which needs administrator rights, and throws without them.
        for link in junctions do
            try if Directory.Exists link then Directory.Delete(link) with _ -> ()
        try Directory.Delete(fixture, true) with ex -> eprintfn "Could not remove the fixture %s: %s" fixture ex.Message

let thisPc (dev: CleanTarget list) =
    let engine = ScanEngine()
    let found =
        engine.AnalyzeTargets dev
        |> List.filter (fun r -> r.Exists)
        |> List.groupBy (fun r -> r.Target.Name)
        |> List.map (fun (name, results) -> name, results |> List.sumBy (fun r -> r.EstimatedBytes), results.Head.Target.CheckFirst)
        |> List.sortByDescending (fun (_, bytes, _) -> bytes)
    printfn "On this PC (read-only): %d of 38 developer cache groups exist." found.Length
    for (name, bytes, checkFirst) in found do
        printfn "  %-32s %12s%s" name (ByteSizeLib.ByteSize.FromBytes(float bytes).ToString()) (if checkFirst then "  (check first)" else "")

let find<'T when 'T :> Control> (root: Control) (predicate: 'T -> bool) =
    root.GetVisualDescendants() |> Seq.choose (fun c -> match box c with :? 'T as c when predicate c -> Some c | _ -> None) |> Seq.toList

/// The real window, headless. It analyzes this PC's browser caches (read-only) and never cleans.
let mainWindow visitScanningPages =
    AppBuilder.Configure<App>().UseSkia().UseHeadless(AvaloniaHeadlessPlatformOptions(UseHeadlessDrawing = false)).SetupWithoutStarting() |> ignore
    AvaloniaSynchronizationContext.InstallIfNeeded()
    let startup = Stopwatch.StartNew()
    let window = MainWindow()
    window.Show()
    printfn "The main window took %d ms to build and show." startup.ElapsedMilliseconds
    let pump () = Dispatcher.UIThread.RunJobs()
    pump()
    let menu = find<TreeMenu> window (fun _ -> true) |> List.head
    let page key =
        menu.SelectedItem <- (menu.Items |> Seq.cast<obj> |> Seq.pick (function :? TreeMenuItem as item when item.Tag = box key -> Some item | _ -> None))
        pump()
    let button text = find<Button> window (fun b -> match b.Content with :? string as s -> s = text | _ -> false) |> List.head
    let click text = (button text).RaiseEvent(RoutedEventArgs(Button.ClickEvent)); pump()
    let selection () = (find<TextBlock> window (fun t -> not (isNull t.Text) && t.Text.StartsWith("SELECTED: ", StringComparison.Ordinal))).Head.Text
    let built () =
        [ for item in menu.Items |> Seq.cast<obj> do
            match item with
            | :? TreeMenuItem as item ->
                match item.Tag, item.Content with
                | (:? NavKey as key), (:? ContentControl as host) when not (isNull host.Content) -> key
                | _ -> ()
            | _ -> () ]
    let onOpen = [ NavBrowsers; NavSpaceMap; NavRecoverySources; NavRecoveredFiles; NavWindowsLeftovers; NavVirtualDisks; NavInstalledApps; NavStartup; NavDrivers; NavOptimize; NavSleep ]
    check (built() |> List.forall (fun key -> not (List.contains key onOpen))) "A page was built before it was opened"
    check (find<CheckBox> window (fun _ -> true)).IsEmpty "Cleaner groups were built before a cleaner page was opened"
    // These scan the PC (read-only) when opened, so only with --this-pc.
    let scanning = [ NavRecoverySources; NavVirtualDisks; NavInstalledApps; NavStartup ]
    for key in onOpen |> List.filter (fun key -> visitScanningPages || not (List.contains key scanning)) do
        let visit = Stopwatch.StartNew()
        page key
        if visitScanningPages then printfn "  %A opened in %d ms" key visit.ElapsedMilliseconds
        check (List.contains key (built())) (sprintf "%A stayed empty" key)
        check (find<TextBlock> window (fun t -> not (isNull t.Text) && t.Text.StartsWith("This page couldn't be opened", StringComparison.Ordinal))).IsEmpty (sprintf "%A failed to open" key)
    page NavDashboard
    printfn "PASS: pages are built only when opened."
    let cleaner = Stopwatch.StartNew()
    page (NavCleaner BrowserCache)
    printfn "The first cleaner page took %d ms to open." cleaner.ElapsedMilliseconds
    check (not ((selection()).StartsWith("SELECTED: 0 /", StringComparison.Ordinal))) "Browser caches should start selected"
    for category in [ SystemTemporary; ApplicationCache; DevelopmentTools; GamingCache; PrivacyData; BrowserCache ] do
        page (NavCleaner category)
        click "Select none"
    page NavBrowsers
    page (NavCleaner BrowserCache)
    check ((selection()).StartsWith("SELECTED: 0 /", StringComparison.Ordinal)) "Unticking every group selected them again"
    page NavBrowsers
    click "Open cleanup rules"
    check ((menu.SelectedItem :?> TreeMenuItem).Tag = box (NavCleaner BrowserCache)) "Open cleanup rules didn't open Browser Cleanup"
    click "Analyze"
    check (not (button "Clean selected").IsEnabled && not (button "Analyze").IsEnabled) "A cleanup could start during an analysis"
    let timer = Stopwatch.StartNew()
    while not (button "Analyze").IsEnabled && timer.Elapsed < TimeSpan.FromSeconds(120.0) do
        pump()
        Thread.Sleep(20)
    check ((button "Analyze").IsEnabled && (button "Clean selected").IsEnabled) "The cleaner stayed busy after its analysis"
    // The cards on screen are updated, not built again.
    pump()
    let boxes () = find<CheckBox> window (fun box -> box.DataContext :? CleanerRow)
    let before = boxes()
    check (not before.IsEmpty && (find<TextBlock> window (fun t -> not (isNull t.Text) && t.Text.Contains "| Not analyzed |")).IsEmpty) "The cards don't show the analysis"
    click "Select all"
    let after = boxes()
    check (List.forall2 (fun a b -> Object.ReferenceEquals(a, b)) before after) "Select all built the cards again"
    check (after |> List.forall (fun box -> box.IsChecked = Nullable true) && (selection()) = sprintf "SELECTED: %d / %d" after.Length after.Length) "Select all isn't shown"
    after.Head.IsChecked <- Nullable false
    check ((selection()) = sprintf "SELECTED: %d / %d" (after.Length - 1) after.Length) "Unticking one card didn't change the count"
    click "Select none"
    check (boxes() |> List.forall (fun box -> box.IsChecked = Nullable false)) "Select none isn't shown"
    page NavDashboard
    let loading () = not (find<TextBlock> window (fun t -> t.Text = "Loading...")).IsEmpty
    let bars () = find<ProgressBar> window (fun bar -> bar.IsEffectivelyVisible)
    let load = Stopwatch.StartNew()
    while (loading() || bars().Length < 2) && load.Elapsed < TimeSpan.FromSeconds(30.0) do
        pump()
        Thread.Sleep(20)
    check (not (loading())) "The Dashboard's system details never loaded"
    check (bars() |> List.forall (fun bar -> bar.Value > 0.0 && bar.Value <= 100.0) && bars().Length >= 2) "The Dashboard shows no memory or drive use"
    let render name =
        use frame = window.CaptureRenderedFrame()
        let preview = Path.Combine(repo, ".build", name + ".png")
        frame.Save(preview, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default)
        printfn "Rendered page: %s" preview
    render "dashboard"
    page (NavCleaner ApplicationCache)
    check (not (find<Tag> window (fun tag -> Object.Equals(tag.Content, "Check first"))).IsEmpty) "Check first groups have no tag"
    render "cleaner"
    window.Width <- window.MinWidth
    window.Height <- window.MinHeight
    pump()
    render "cleaner-smallest"
    for key, name in [ NavOptimize, "optimize"; NavDrivers, "drivers"; NavDashboard, "dashboard"; NavSpaceMap, "space-map" ] do
        page key
        render (name + "-smallest")
    page (NavCleaner ApplicationCache)
    window.Width <- 1200.0
    window.Height <- 850.0
    pump()
    page NavOptimize
    render "optimize"
    page NavDashboard
    check (find<Border> window (fun border -> border.Bounds.Width > 700.0 && Object.Equals(border.Background, Brushes.White))).IsEmpty "A white strip is showing in the dark window"
    click "Open Space map"
    check ((menu.SelectedItem :?> TreeMenuItem).Tag = box NavSpaceMap) "The Dashboard shortcut didn't open its page"
    // Command Center is a real Command Prompt.
    page NavTerminal
    let terminal = (find<Iciclecreek.Terminal.TerminalControl> window (fun _ -> true)).Head
    let screen () =
        let buffer = terminal.Terminal.Buffer
        String.Join("\n", seq { for i in 0 .. buffer.Lines.Length - 1 do
                                    let line = buffer.Lines[i]
                                    if not (isNull line) then line.TranslateToString(true) })
    let until what ready =
        let wait = Stopwatch.StartNew()
        while not (ready ()) && wait.Elapsed < TimeSpan.FromSeconds 30.0 do
            pump()
            Thread.Sleep 20
        check (ready ()) (sprintf "%s\n%s" what (screen()))
    let typed (command: string) = terminal.SendInputAsync(command + "\r") |> ignore
    let atPrompt () = terminal.CurrentLineText.TrimEnd().EndsWith("System32>", StringComparison.OrdinalIgnoreCase)
    until "The prompt didn't start" (fun () -> (screen()).Contains "Microsoft Windows [" && atPrompt ())
    check (terminal.IsKeyboardFocusWithin) "The prompt isn't ready to type into"
    let shell = terminal.Pid
    typed "echo it-is-%OS%"
    until "A typed command didn't run" (fun () -> (screen()).Contains "it-is-Windows_NT" && atPrompt ())
    // The README shows this picture, so it has nothing from this PC in it.
    typed "cls & ver"
    typed "ping -n 2 127.0.0.1"
    until "Ping didn't finish" (fun () -> (screen()).Contains "Average =" && atPrompt ())
    render "command-center"
    typed "doskey /macros"
    let shown (item: PromptShortcut) = (screen()).Contains(item.Name + "=", StringComparison.Ordinal)
    until "A shortcut is missing" (fun () -> PromptShortcuts.all |> List.forall shown && atPrompt ())
    click "🔍 Top Processes"
    until "Top Processes showed nothing" (fun () -> (screen()).Contains "RAM(MB)" && (screen()).Contains "-----------" && atPrompt ())
    // A command keeps running while another page is open.
    typed "ping -n 3 127.0.0.1 >nul & echo still-%OS%"
    page NavDashboard
    let away = Stopwatch.StartNew()
    while away.Elapsed < TimeSpan.FromSeconds 3.0 do
        pump()
        Thread.Sleep 20
    page NavTerminal
    until "Changing pages stopped the command" (fun () -> (screen()).Contains "still-Windows_NT" && atPrompt ())
    check (terminal.Pid = shell) "Changing pages started another prompt"
    // Long output: the prompt stays in view.
    typed "for /l %i in (1,1,500) do @echo line %i"
    until "Long output didn't finish" (fun () -> (screen()).Contains "line 500" && atPrompt ())
    check terminal.IsFollowingTail "The newest line isn't in view"
    window.Width <- window.MinWidth
    window.Height <- window.MinHeight
    pump()
    render "command-center-smallest"
    window.Width <- 1200.0
    window.Height <- 850.0
    pump()
    click "🧹 Clear"
    until "Clear left old output on the screen" (fun () -> atPrompt () && not ((screen()).Contains "line 499"))
    typed "exit"
    until "Exit didn't give a fresh prompt" (fun () -> terminal.Pid <> shell && (screen()).Contains "Microsoft Windows [" && atPrompt ())
    let lastShell = terminal.Pid
    // Plumbyr's own messages have their own tab. A flood is batched, and only the newest lines are kept.
    let tabs = (find<TabControl> window (fun tabs -> tabs.ItemCount = 2 && (tabs.Items[1] :?> TabItem).Header = box "Activity log")).Head
    tabs.SelectedIndex <- 1
    pump()
    let editor = (find<AvaloniaEdit.TextEditor> window (fun _ -> true)).Head
    for i in 1 .. 6000 do AppLogging.show (sprintf "A message from Plumbyr to fill up the log, number %d" i)
    until "The newest message is missing after a flood" (fun () -> editor.Text.Contains "number 6000")
    check (editor.Text.Length <= 200000 && editor.Text.Length > 100000 && editor.Text.StartsWith("[", StringComparison.Ordinal)) (sprintf "The log wasn't trimmed to whole recent lines: %d characters" editor.Text.Length)
    render "activity-log"
    click "🧹 Clear"
    check (editor.Text = "") "Clear left old messages behind"
    window.Close()
    pump()
    let ended () = try Process.GetProcessById(lastShell).HasExited with :? ArgumentException -> true
    let closing = Stopwatch.StartNew()
    while not (ended ()) && closing.Elapsed < TimeSpan.FromSeconds 10.0 do Thread.Sleep 20
    check (ended ()) "Closing Plumbyr left its Command Prompt running"
    printfn "PASS: Command Center runs a real Command Prompt that survives page changes and ends with Plumbyr."
    printfn "PASS: the cleaner keeps an empty selection, opens Browser Cleanup as its own page, and runs one task at a time."

/// Errors nobody caught reach the log. Runs after the window test, which starts the dispatcher.
let errorLogging () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()
    let previous = Serilog.Log.Logger
    let sink = { new Serilog.Core.ILogEventSink with member _.Emit(entry) = logged.Enqueue(string entry.Exception) }
    Serilog.Log.Logger <- Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger()
    try
        ErrorLogging.watchTasks ()
        ErrorLogging.watchWindow ()
        let has (text: string) = logged |> Seq.exists (fun entry -> entry.Contains(text, StringComparison.Ordinal))
        // Started the way the pages start work: nobody waits for it.
        let abandon () = task { do! System.Threading.Tasks.Task.Yield()
                                failwith "abandoned fixture" } |> ignore
        System.Threading.Tasks.Task.Run(abandon).Wait()
        let timer = Stopwatch.StartNew()
        while not (has "abandoned fixture") && timer.Elapsed < TimeSpan.FromSeconds 10.0 do
            Thread.Sleep 20
            GC.Collect()
            GC.WaitForPendingFinalizers()
        check (has "abandoned fixture") "A failed background task wasn't logged"
        Dispatcher.UIThread.Post(fun () -> failwith "window fixture")
        let raised = try Dispatcher.UIThread.RunJobs(); false with ex -> ex.Message.Contains "window fixture"
        check (raised && has "window fixture") "An error in the window wasn't logged, or was swallowed"
    finally Serilog.Log.Logger <- previous
    printfn "PASS: errors in background tasks and in the window are logged."

[<STAThread; EntryPoint>]
let main argv =
    payloads ()
    systemInfo ()
    ruleFiles ()
    browserRules ()
    cleaningHistory ()
    let all = RuleLoader.loadAllRules rulesDir
    let dev = devRules all
    systemRules all
    devPathsAreSafe dev all
    scannerFixtures ()
    mainWindow (argv |> Array.contains "--this-pc")
    errorLogging ()
    if argv |> Array.contains "--this-pc" then thisPc dev
    0
