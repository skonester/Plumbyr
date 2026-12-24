// Checks the cleanup rules and the scanner that runs them. Rule checks only read the rule
// files; scanner checks work in a temporary fixture folder. Nothing on this PC is cleaned.
// Pass --this-pc to also list which developer caches exist here (read-only).
open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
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
        // RuleLoader reports a broken file only on the console, so parse it strictly first.
        use _ = JsonDocument.Parse(File.ReadAllText file)
        let name = Path.GetFileName file
        let targets = RuleLoader.loadRulesFromFile file
        // misc.json only lists protected event logs.
        if name <> "misc.json" then check (not targets.IsEmpty) (sprintf "%s yields no cleanup targets" name)
    let embedded = AppFiles.get "win32rules/devtools.json"
    check (File.ReadAllBytes embedded = File.ReadAllBytes devFile) "The embedded devtools.json differs from win32rules/devtools.json"
    printfn "PASS: every rule file parses and loads, and devtools.json is embedded in the app."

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

[<EntryPoint>]
let main argv =
    ruleFiles ()
    let all = RuleLoader.loadAllRules rulesDir
    let dev = devRules all
    devPathsAreSafe dev all
    scannerFixtures ()
    if argv |> Array.contains "--this-pc" then thisPc dev
    0
