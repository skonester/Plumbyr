namespace WindowsCleaner

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO

module CleanTargets =
    let private cachedTargets = lazy (RuleLoader.loadAllRules (AppFiles.rulesDirectory()))
    let private protectedLogs = lazy (RuleLoader.loadProtectedEventLogs (AppFiles.rulesDirectory()))

    let getAllTargets () = cachedTargets.Value

    /// Whether a file is an event log that cleanup must keep: one on the protected list, or a
    /// copy Windows archived from it when it filled up ("Archive-Security-2026-01-31-….evtx").
    let isProtectedEventLog (fileName: string) =
        let equals (a: string) b = String.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        equals (Path.GetExtension fileName) ".evtx"
        && match protectedLogs.Value with
           | None -> true
           | Some names ->
               names |> List.exists (fun name ->
                   equals fileName name
                   || fileName.StartsWith("Archive-" + Path.GetFileNameWithoutExtension name + "-", StringComparison.OrdinalIgnoreCase))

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
    /// "Check first" group costs a long re-download, a rebuild, a re-index or recovery data,
    /// so both wait for the user to tick them.
    let selectedByDefault (target: CleanTarget) =
        target.Category <> PrivacyData && not target.CheckFirst

    /// The names of every process running now.
    let runningProcesses () =
        let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        for proc in Process.GetProcesses() do
            use proc = proc
            try names.Add(proc.ProcessName) |> ignore
            with :? InvalidOperationException -> () // It exited meanwhile.
        names

    /// Whether any of the app's processes is in <paramref name="running"/>.
    let isOpen (running: HashSet<string>) (close: CloseFirst) =
        close.Processes |> List.exists running.Contains

    /// "Visual Studio Code" or "a JetBrains IDE" at the start of a sentence.
    let sentenceStart (text: string) =
        if String.IsNullOrEmpty text then text
        else string (Char.ToUpperInvariant text.[0]) + text.Substring(1)
