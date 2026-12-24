namespace WindowsCleaner

open System
open System.Diagnostics
open System.IO

module CleanTargets =
    let mutable private cachedTargets: CleanTarget list option = None

    let getAllTargets () =
        match cachedTargets with
        | Some targets -> targets
        | None ->
            let targets = RuleLoader.loadAllRules (AppFiles.rulesDirectory())
            cachedTargets <- Some targets
            targets

    let getCategoryName category =
        match category with
        | SystemTemporary -> "System"
        | BrowserCache -> "Browsers"
        | DevelopmentTools -> "Developer tools"
        | GamingCache -> "Gaming/GPU"
        | WindowsLogs -> "Logs"
        | ApplicationCache -> "Applications"
        | UserTemporary -> "User Data"
        | UpdateCache -> "Updates"
        | PrivacyData -> "Privacy Data"

    /// Whether a page selects the group for the user. Privacy data signs people out, and a
    /// "Check first" group costs a long re-download, a rebuild or a re-index, so both wait
    /// for the user to tick them.
    let selectedByDefault (target: CleanTarget) =
        target.Category <> PrivacyData && not target.CheckFirst

    /// Whether any of the app's processes is running now.
    let isOpen (close: CloseFirst) =
        close.Processes
        |> List.exists (fun name ->
            let running = Process.GetProcessesByName(name)
            for proc in running do proc.Dispose()
            running.Length > 0)

    /// "Visual Studio Code" or "a JetBrains IDE" at the start of a sentence.
    let sentenceStart (text: string) =
        if String.IsNullOrEmpty text then text
        else string (Char.ToUpperInvariant text.[0]) + text.Substring(1)
