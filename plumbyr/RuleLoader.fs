namespace WindowsCleaner

open System
open System.IO
open System.Text.Json
open Serilog

module RuleLoader =
    // Missing and null properties read as None. A value of the wrong type throws, which rejects
    // the whole file: a mistyped "checkFirst" must not turn into an ordinary cleanup target.
    let private property (name: string) (read: JsonElement -> 'T) (item: JsonElement) =
        match item.TryGetProperty name with
        | true, value when value.ValueKind <> JsonValueKind.Null ->
            try Some (read value)
            with :? InvalidOperationException as ex -> raise (JsonException(sprintf "\"%s\" has the wrong type." name, ex))
        | _ -> None

    let private stringOf (value: JsonElement) =
        match value.GetString() with
        | null -> raise (JsonException "Expected text, not null.")
        | text -> text

    let private text name = property name stringOf
    let private flag name = property name (fun value -> value.GetBoolean())
    let private array name read = property name (fun value -> [| for item in value.EnumerateArray() -> read item |])
    let private texts name = array name stringOf

    let private parseTarget item : JsonTarget =
        { path = text "path" item
          subcategory = text "subcategory" item
          description = text "description" item
          needsAdmin = flag "needsAdmin" item
          checkFirst = flag "checkFirst" item }

    let private parseApp item : JsonApp =
        { name = text "name" item
          paths = texts "paths" item
          description = text "description" item
          childSubdir = text "childSubdir" item
          checkFirst = flag "checkFirst" item
          closeFirst = item |> property "closeFirst" (fun close -> { app = text "app" close; processes = texts "processes" close }) }

    let private parseDatabase item : DatabaseTarget =
        { label = text "label" item
          basePath = text "basePath" item
          dbFiles =
            item |> property "dbFiles" (fun files ->
                if files.ValueKind = JsonValueKind.String then [| stringOf files |]
                else [| for file in files.EnumerateArray() -> stringOf file |])
          multiProfile = flag "multiProfile" item
          description = text "description" item }

    let private parseRules (json: string) : RulesFile =
        use document = JsonDocument.Parse(json)
        let root = document.RootElement
        { ruleType = text "type" root
          cleanTargets = array "cleanTargets" parseTarget root
          singleFileTargets = array "singleFileTargets" parseTarget root
          apps = array "apps" parseApp root
          chromiumCacheDirs =
            root |> property "chromiumCacheDirs" (fun dirs ->
                { cache = text "cache" dirs; codeCache = text "codeCache" dirs
                  gpuCache = text "gpuCache" dirs; serviceWorker = text "serviceWorker" dirs })
          chromium = root |> array "chromium" (fun browser ->
                { key = text "key" browser; basePath = text "base" browser
                  cacheBase = text "cacheBase" browser; profileAtBase = flag "profileAtBase" browser })
          firefox = root |> property "firefox" (fun firefox -> { cache = text "cache" firefox })
          firefoxForks = root |> array "firefoxForks" (fun fork -> { key = text "key" fork; cache = text "cache" fork })
          libraries = texts "libraries" root
          redistPatterns = texts "redistPatterns" root
          sharedDbFileSets = root |> property "sharedDbFileSets" (fun sets -> { chromium = texts "chromium" sets; firefox = texts "firefox" sets })
          targets = array "targets" parseDatabase root
          protectedEventLogs = texts "protectedEventLogs" root }

    let private valueOr defaultValue value =
        defaultArg value defaultValue

    let private nonEmpty value =
        match value with
        | Some text when not (String.IsNullOrWhiteSpace text) -> Some text
        | _ -> None

    let private folderVariables = lazy (
        let folder (special: Environment.SpecialFolder) = Environment.GetFolderPath(special)
        [
            "${LOCALAPPDATA}", folder Environment.SpecialFolder.LocalApplicationData
            "${LOCALLOW}", Win32.localLowFolder()
            "${APPDATA}", folder Environment.SpecialFolder.ApplicationData
            "${WINDIR}", folder Environment.SpecialFolder.Windows
            "${SYSTEMDRIVE}", Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\')
            "${PROGRAMDATA}", folder Environment.SpecialFolder.CommonApplicationData
            "${PROGRAMFILES}", folder Environment.SpecialFolder.ProgramFiles
            "${PROGRAMFILES_X86}", folder Environment.SpecialFolder.ProgramFilesX86
            "${HOME}", folder Environment.SpecialFolder.UserProfile
            "${USERPROFILE}", folder Environment.SpecialFolder.UserProfile
        ])

    let expandPath (path: string) =
        if String.IsNullOrEmpty(path) then ""
        else
            let mutable result = path.Replace("/", "\\")
            for (var, value) in folderVariables.Value do
                result <- result.Replace(var, value)
            result

    let mapCategory (ruleType: string) =
        match ruleType.ToLowerInvariant() with
        | "system" -> SystemTemporary
        | "browsers" -> BrowserCache
        | "apps" -> ApplicationCache
        | "gaming" -> GamingCache
        | "gpu-cache" -> GamingCache
        | "steam" -> GamingCache
        | "databases" -> PrivacyData
        | "devtools" -> DevelopmentTools
        | "misc" -> UserTemporary
        | _ -> ApplicationCache

    let private targetFromJsonTarget fileName cat recursive deleteFolder estimatedSize (target: JsonTarget) =
        match nonEmpty target.path with
        | Some path ->
            Some {
                Name = valueOr "Unknown" target.subcategory
                Path = expandPath path
                IsRecursive = recursive
                DeleteFolder = deleteFolder
                Category = cat
                EstimatedSize = estimatedSize
                Description = valueOr "" target.description
                NeedsAdmin = valueOr false target.needsAdmin
                SourceFile = fileName
                CheckFirst = valueOr false target.checkFirst
                CloseFirst = None
            }
        | None -> None

    let private appTargets fileName cat (app: JsonApp) =
        let name = valueOr "Unknown" app.name
        let desc = valueOr "" app.description
        let childSubdir = valueOr "" app.childSubdir
        let checkFirst = valueOr false app.checkFirst
        let closeFirst =
            app.closeFirst
            |> Option.bind (fun close ->
                let processes =
                    close.processes
                    |> Option.defaultValue [||]
                    |> Array.filter (String.IsNullOrWhiteSpace >> not)
                    |> Array.toList
                if processes.IsEmpty then None
                else Some { App = valueOr name close.app; Processes = processes })

        app.paths
        |> Option.defaultValue [||]
        |> Array.choose (fun rawPath ->
            if String.IsNullOrWhiteSpace rawPath then None
            else
                let fullPath =
                    if String.IsNullOrWhiteSpace childSubdir then rawPath
                    else Path.Combine(rawPath, childSubdir)

                Some {
                    Name = name
                    Path = expandPath fullPath
                    IsRecursive = true
                    DeleteFolder = true
                    Category = cat
                    EstimatedSize = "Calculating..."
                    Description = desc
                    NeedsAdmin = false
                    SourceFile = fileName
                    CheckFirst = checkFirst
                    CloseFirst = closeFirst
                })
        |> Array.toList

    let private browserTargets fileName cat (rules: RulesFile) =
        let targets = ResizeArray<CleanTarget>()

        let cacheDirs = valueOr { cache = None; codeCache = None; gpuCache = None; serviceWorker = None } rules.chromiumCacheDirs
        let cachePaths =
            [|
                valueOr "Cache/Cache_Data" cacheDirs.cache
                valueOr "Code Cache" cacheDirs.codeCache
                valueOr "GPUCache" cacheDirs.gpuCache
                valueOr "Service Worker/CacheStorage" cacheDirs.serviceWorker
            |]
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.distinct

        for browser in Option.defaultValue [||] rules.chromium do
            let key = valueOr "Unknown" browser.key
            // The scanner resolves the wildcard, so a profile added while Plumbyr is open is found too.
            let folders =
                [ if valueOr false browser.profileAtBase then ""
                  "Default"
                  "Profile *" ]
            for basePath in List.choose nonEmpty [ browser.basePath; browser.cacheBase ] do
                for folder in folders do
                    for cachePath in cachePaths do
                        targets.Add({
                            Name = sprintf "%s Cache" key
                            Path = expandPath (Path.Combine(basePath, folder, cachePath))
                            IsRecursive = true
                            DeleteFolder = true
                            Category = cat
                            EstimatedSize = "Browser"
                            Description = "Browser cache, code cache, GPU cache, and service worker storage of every profile"
                            NeedsAdmin = false
                            SourceFile = fileName
                            CheckFirst = false
                            CloseFirst = None
                        })

        let addFirefoxTargets browserName cacheBase =
            targets.Add({
                Name = sprintf "%s Cache" browserName
                Path = Path.Combine(expandPath cacheBase, "*", "cache2")
                IsRecursive = true
                DeleteFolder = true
                Category = cat
                EstimatedSize = "Browser"
                Description = "Firefox-family profile cache"
                NeedsAdmin = false
                SourceFile = fileName
                CheckFirst = false
                CloseFirst = None
            })

        match rules.firefox |> Option.bind (fun firefox -> nonEmpty firefox.cache) with
        | Some cacheBase -> addFirefoxTargets "Firefox" cacheBase
        | None -> ()

        for fork in Option.defaultValue [||] rules.firefoxForks do
            match nonEmpty fork.cache with
            | Some cacheBase -> addFirefoxTargets (valueOr "Firefox fork" fork.key) cacheBase
            | None -> ()

        List.ofSeq targets

    let private steamTargets fileName cat (rules: RulesFile) =
        let redistPatterns =
            rules.redistPatterns
            |> Option.defaultValue [||]
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.distinct

        rules.libraries
        |> Option.defaultValue [||]
        |> Array.filter (String.IsNullOrWhiteSpace >> not)
        |> Array.collect (fun library ->
            let libraryPath = expandPath library
            redistPatterns
            |> Array.map (fun pattern ->
                {
                    Name = "Steam Redistributables"
                    Path = Path.Combine(libraryPath, "steamapps", "common", "*", pattern)
                    IsRecursive = true
                    DeleteFolder = true
                    Category = cat
                    EstimatedSize = "Steam"
                    Description = "Per-game redistributable installers and setup folders; games keep their main files"
                    NeedsAdmin = false
                    SourceFile = fileName
                    CheckFirst = false
                    CloseFirst = None
                }))
        |> Array.toList

    let private databaseTargets fileName cat (rules: RulesFile) =
        let sharedSets = valueOr { chromium = None; firefox = None } rules.sharedDbFileSets

        let resolveDbFiles (dbFiles: string[] option) =
            match dbFiles with
            | Some [| alias |] when alias.Equals("$chromium", StringComparison.OrdinalIgnoreCase) -> valueOr [||] sharedSets.chromium
            | Some [| alias |] when alias.Equals("$firefox", StringComparison.OrdinalIgnoreCase) -> valueOr [||] sharedSets.firefox
            | Some files -> files |> Array.filter (String.IsNullOrWhiteSpace >> not)
            | None -> [||]

        rules.targets
        |> Option.defaultValue [||]
        |> Array.collect (fun target ->
            match nonEmpty target.basePath with
            | None -> [||]
            | Some basePath ->
                let expandedBase = expandPath basePath
                let profileSegment =
                    if valueOr false target.multiProfile then "*" else ""

                resolveDbFiles target.dbFiles
                |> Array.map (fun dbFile ->
                    let path =
                        if String.IsNullOrWhiteSpace profileSegment then
                            Path.Combine(expandedBase, dbFile)
                        else
                            Path.Combine(expandedBase, profileSegment, dbFile)

                    {
                        Name = sprintf "%s Databases" (valueOr "Unknown" target.label)
                        Path = path
                        IsRecursive = false
                        DeleteFolder = false
                        Category = cat
                        EstimatedSize = "Database"
                        Description = valueOr "" target.description
                        NeedsAdmin = false
                        SourceFile = fileName
                        CheckFirst = false
                        CloseFirst = None
                    }))
        |> Array.toList

    let loadRulesFromFile (filePath: string) : CleanTarget list =
        try
            let json = File.ReadAllText(filePath)
            let rules = parseRules json

            let fileName = Path.GetFileName(filePath)
            let ruleType = valueOr "apps" rules.ruleType
            let cat = mapCategory ruleType

            let cleanTargets =
                rules.cleanTargets
                |> Option.defaultValue [||]
                |> Array.choose (targetFromJsonTarget fileName cat true true "Unknown")
                |> Array.toList

            let singleFileTargets =
                rules.singleFileTargets
                |> Option.defaultValue [||]
                |> Array.choose (targetFromJsonTarget fileName cat false false "File")
                |> Array.toList

            let appRuleTargets =
                rules.apps
                |> Option.defaultValue [||]
                |> Array.toList
                |> List.collect (appTargets fileName cat)

            let browserRuleTargets =
                if ruleType.Equals("browsers", StringComparison.OrdinalIgnoreCase) then
                    browserTargets fileName cat rules
                else []

            let steamRuleTargets =
                if ruleType.Equals("steam", StringComparison.OrdinalIgnoreCase) then
                    steamTargets fileName cat rules
                else []

            let databaseRuleTargets =
                if ruleType.Equals("databases", StringComparison.OrdinalIgnoreCase) then
                    databaseTargets fileName cat rules
                else []

            [
                cleanTargets
                singleFileTargets
                appRuleTargets
                browserRuleTargets
                steamRuleTargets
                databaseRuleTargets
            ]
            |> List.concat
        with ex ->
            Log.Warning(ex, "Could not load cleanup rules from {Path}", filePath)
            []

    /// File names of the event logs that cleanup must never delete, from misc.json. None when
    /// the list can't be read, so the caller can protect every event log instead.
    let loadProtectedEventLogs (rulesDir: string) : string list option =
        try
            let json = File.ReadAllText(Path.Combine(rulesDir, "misc.json"))
            let names =
                (parseRules json).protectedEventLogs
                |> Option.defaultValue [||]
                |> Array.filter (String.IsNullOrWhiteSpace >> not)
                |> Array.toList
            if names.IsEmpty then None else Some names
        with ex ->
            Log.Warning(ex, "Could not load the protected event logs; every event log will be kept")
            None

    let loadAllRules (rulesDir: string) : CleanTarget list =
        if not (Directory.Exists(rulesDir)) then []
        else
            Directory.GetFiles(rulesDir, "*.json")
            |> Array.toList
            |> List.collect loadRulesFromFile
            |> List.distinctBy (fun t ->
                let normalizedPath =
                    if String.IsNullOrWhiteSpace(t.Path) then ""
                    else t.Path.Trim().TrimEnd('\\').ToLowerInvariant()
                (t.Name.Trim().ToLowerInvariant(), normalizedPath, t.Category))
