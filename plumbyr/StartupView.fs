namespace WindowsCleaner

open System
open System.Collections.Generic
open System.Security.Principal
open System.Threading
open System.Threading.Tasks
open Avalonia.Controls
open Synthora.Controls
open Tidy.Core.Apps
open Tidy.Core.Models
open Tidy.Core.Startup

/// What the Startup page asks of Windows, so a test can stand in for it.
type StartupBackend =
    { Scan: CancellationToken -> StartupItem list
      /// Watches the running items' processes for a few seconds; items with none running are left out.
      Measure: StartupItem list -> CancellationToken -> Task<Dictionary<string, RunningCost>>
      /// Turns an item on or off with Windows' own switch. Returns why it couldn't, or None.
      Switch: StartupItem -> bool -> string option
      /// What Windows recorded at this account's last sign-in. Plumbyr runs as administrator, so it can read them.
      SignIn: unit -> SignInProcess list }

module StartupBackend =
    let windows () =
        let scanner = StartupScanner(StartupCatalog.Default, AppCatalog.Default, ResolveIcons = false)
        { Scan = fun ct -> scanner.Scan(ct) |> Seq.toList
          Measure = fun items ct -> StartupCost.SampleAsync(ResizeArray items, ct)
          Switch = fun item enable -> StartupSwitch.Apply(scanner.Places, item, enable, DateTime.UtcNow) |> Option.ofObj
          SignIn = fun () ->
            use me = WindowsIdentity.GetCurrent()
            SignInRecords.Read(me.User.Value) |> Seq.toList }

type StartupRow(item: StartupItem, requestSwitch: StartupRow -> bool -> unit) =
    inherit ObservableRow()
    let mutable enabled = item.IsEnabled
    let mutable switching = false
    let mutable measured = false
    let mutable running: RunningCost option = None
    let mutable signIn: SignInCost option = None

    member _.Item = item
    member _.Name = item.Name
    member _.Publisher = if String.IsNullOrWhiteSpace item.Publisher then "—" else item.Publisher
    member _.Source =
        let place =
            match item.Source with
            | StartupSource.Registry -> "Run key"
            | StartupSource.StartupFolder -> "Startup folder"
            | StartupSource.StoreApp -> "Store app"
            | StartupSource.ScheduledTask -> "Scheduled task"
            | _ -> "Other"
        if item.ForEveryone then place + " (all users)" else place
    member _.Advice =
        if item.IsProgramMissing then "Program missing"
        elif item.Safety = SafetyLevel.Safe then "Safe to turn off"
        else "Check first"
    member _.Explanation = item.Explanation
    member _.Command = item.Command
    member _.Added = PageKit.localDate item.AddedUtc
    member _.AddedSort = if item.AddedUtc.HasValue then item.AddedUtc.Value else DateTime.MinValue

    /// The row's switch. Setting it asks the page to flip Windows' switch; the value only
    /// changes once Windows has, so a refused change springs back.
    member this.Enabled
        with get () = enabled
        and set (value: bool) =
            if value <> enabled && not switching then
                switching <- true
                this.Notify("CanSwitch")
                requestSwitch this value
    member _.CanSwitch = not switching
    member _.IsSwitching = switching
    member this.FinishSwitch(state: bool) =
        switching <- false
        enabled <- state
        this.Notify("Enabled", "CanSwitch", "State")
    member _.State = if enabled then "On" else "Off"

    member _.IsRunning = running.IsSome
    member _.MemoryBytes = running |> Option.map (fun r -> r.MemoryBytes) |> Option.defaultValue -1L
    member _.Memory =
        match running with
        | Some r -> PageKit.formatBytes r.MemoryBytes
        | None -> if measured then "Not running" else ""
    member _.CpuFraction = running |> Option.map (fun r -> r.CpuFraction) |> Option.defaultValue -1.0
    member _.Cpu = running |> Option.map (fun r -> sprintf "%.1f%%" (r.CpuFraction * 100.0)) |> Option.defaultValue ""
    member _.SignInMilliseconds = signIn |> Option.map (fun s -> s.CpuMilliseconds) |> Option.defaultValue -1L
    member _.AtSignIn =
        match signIn with
        | Some s -> sprintf "%.1f s CPU, %s read" (float s.CpuMilliseconds / 1000.0) (PageKit.formatBytes s.DiskBytes)
        | None -> ""
    member _.HasSignIn = signIn.IsSome

    member this.SetRunning(cost: RunningCost option) =
        measured <- true
        running <- cost
        this.Notify("Memory", "MemoryBytes", "Cpu", "CpuFraction", "IsRunning")
    member this.SetSignIn(cost: SignInCost option) =
        signIn <- cost
        this.Notify("AtSignIn", "SignInMilliseconds", "HasSignIn")

/// Everything that starts when you sign in, with what each one measurably uses. Each row's
/// switch is the one Task Manager, Settings or Task Scheduler has: nothing is deleted, and
/// every change can be undone there too.
type StartupView(writeToLog: string -> unit, ?backend: StartupBackend) as this =
    inherit UserControl()

    let backend = defaultArg backend (StartupBackend.windows ())
    let mutable rows: StartupRow list = []
    let mutable signInRecords: SignInProcess list option = None
    let mutable scanCts: CancellationTokenSource option = None
    let mutable checkingSignIn = false
    let mutable scanned = false
    let mutable disposed = false

    let status = PageStatus("Scan to list what starts when you sign in.")
    let summary = PageKit.label ()
    let search = PageKit.searchBox "Search names and publishers…"
    let filter = PageKit.choice [| "All"; "On"; "Off" |]
    let sort = PageKit.choice [| "Most memory"; "Most CPU"; "Most at sign-in"; "Name" |]
    let scanButton = PageKit.actionButton "Scan" "Primary"
    let signInButton = PageKit.actionButton "Check sign-in" ""
    let cancelButton = PageKit.actionButton "Cancel" ""
    let table = PageKit.grid ()
    let empty = PageKit.emptyBox ""
    let mutable shownCount = 0

    let scanning () = scanCts.IsSome

    let report (message: string) =
        status.Text <- message
        writeToLog message

    let updateEmpty () =
        empty.IsVisible <- (shownCount = 0)
        empty.Text <-
            if scanning () then "Scanning…"
            elif not scanned then "Select Scan to list what starts when you sign in."
            elif rows.IsEmpty then "Nothing starts when you sign in."
            else "Nothing matches. Clear the search or choose All."

    let refreshControls () =
        updateEmpty ()
        scanButton.IsEnabled <- not (scanning ()) && not checkingSignIn
        signInButton.IsEnabled <- not (scanning ()) && not checkingSignIn && scanned
        cancelButton.IsEnabled <- scanning ()
        status.Busy <- scanning () || checkingSignIn
        signInButton.Content <- if signInRecords.IsSome then "Check sign-in again" else "Check sign-in"

    let updateSummary () =
        if rows.IsEmpty then
            summary.Text <- if scanning () then "Scanning…" elif scanned then "Nothing starts with Windows." else "Not scanned yet."
        else
            let on = rows |> List.filter (fun r -> r.Enabled) |> List.length
            let running = rows |> List.filter (fun r -> r.IsRunning)
            let parts =
                [ sprintf "%d on" on
                  sprintf "%d off" (rows.Length - on)
                  if not running.IsEmpty then
                      sprintf "%d running, using %s" running.Length (PageKit.formatBytes (running |> List.sumBy (fun r -> r.MemoryBytes))) ]
            summary.Text <- String.Join(" · ", parts)

    let rebuild () =
        let query = if isNull search.Text then "" else search.Text.Trim()
        let matches (row: StartupRow) =
            query = "" ||
            row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            row.Item.Publisher.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        let shown =
            rows
            |> List.filter (fun row ->
                match filter.SelectedIndex with
                | 1 -> row.Enabled
                | 2 -> not row.Enabled
                | _ -> true)
            |> List.filter matches
        let byName = StringComparer.CurrentCultureIgnoreCase
        let ordered =
            match sort.SelectedIndex with
            | 1 -> shown |> List.sortWith (fun a b -> match compare b.CpuFraction a.CpuFraction with 0 -> byName.Compare(a.Name, b.Name) | c -> c)
            | 2 -> shown |> List.sortWith (fun a b -> match compare b.SignInMilliseconds a.SignInMilliseconds with 0 -> byName.Compare(a.Name, b.Name) | c -> c)
            | 3 -> shown |> List.sortWith (fun a b -> byName.Compare(a.Name, b.Name))
            | _ -> shown |> List.sortWith (fun a b -> match compare b.MemoryBytes a.MemoryBytes with 0 -> byName.Compare(a.Name, b.Name) | c -> c)
        table.ItemsSource <- List.toArray ordered
        shownCount <- ordered.Length
        updateEmpty ()
        updateSummary ()

    let applySignIn () =
        match signInRecords with
        | Some records when not rows.IsEmpty ->
            let costs = StartupCost.AtSignIn(rows |> List.map (fun r -> r.Item) |> ResizeArray, ResizeArray records)
            for row in rows do
                row.SetSignIn(match costs.TryGetValue(row.Item.Id) with | true, cost -> Some cost | _ -> None)
        | _ -> ()

    let requestSwitch (row: StartupRow) (enable: bool) =
        let item = row.Item
        let verb = if enable then "on" else "off"
        task {
            let! problem =
                PageKit.background (fun () ->
                    try backend.Switch item enable
                    with ex -> Some ex.Message)
            if not disposed then
                match problem with
                | None ->
                    row.FinishSwitch enable
                    report (sprintf "Turned %s %s at sign-in. Task Manager, Settings or Task Scheduler shows the same switch." verb item.Name)
                | Some reason ->
                    row.FinishSwitch (not enable)
                    report (sprintf "%s wasn't turned %s: %s" item.Name verb reason)
                updateSummary ()
        } |> ignore

    let scan () =
        if not (scanning ()) && not checkingSignIn && not disposed then
            let cts = new CancellationTokenSource()
            scanCts <- Some cts
            refreshControls ()
            report "Scanning Run keys, Startup folders, Store apps and sign-in tasks…"
            task {
                try
                    try
                        let! items = PageKit.background (fun () -> backend.Scan cts.Token)
                        rows <- items |> List.map (fun item -> StartupRow(item, requestSwitch))
                        scanned <- true
                        applySignIn ()
                        rebuild ()
                        report (sprintf "Found %s. Measuring what the running ones use for %.0f seconds…"
                                    (PageKit.plural items.Length "startup item" "startup items") StartupCost.SampleLength.TotalSeconds)
                        let! costs = PageKit.backgroundTask (fun () -> backend.Measure items cts.Token)
                        for row in rows do
                            row.SetRunning(match costs.TryGetValue(row.Item.Id) with | true, cost -> Some cost | _ -> None)
                        rebuild ()
                        report (sprintf "Startup scan complete: %s. Memory and CPU are what each one's programs use now; Plumbyr promises no speed-up."
                                    (PageKit.plural items.Length "item" "items"))
                    with
                    | :? OperationCanceledException -> report "Startup scan cancelled."
                    | ex -> report ("[ERROR] Startup scan failed: " + ex.Message)
                finally
                    scanCts <- None
                    cts.Dispose()
                    if not disposed then
                        refreshControls ()
                        updateSummary ()
            } |> ignore

    let checkSignIn () =
        if not (scanning ()) && not checkingSignIn && not disposed then
            checkingSignIn <- true
            refreshControls ()
            report "Reading what Windows recorded at your last sign-in…"
            task {
                try
                    try
                        let! records = PageKit.background backend.SignIn
                        signInRecords <- Some records
                        applySignIn ()
                        rebuild ()
                        if rows |> List.exists (fun r -> r.HasSignIn) then
                            report "Sign-in records read: the CPU time and disk reads Windows recorded in the first minutes after your last sign-in."
                        else
                            report "Windows kept no sign-in records for the items listed here."
                    with ex -> report ("[ERROR] Couldn't read the sign-in records: " + ex.Message)
                finally
                    checkingSignIn <- false
                    if not disposed then refreshControls ()
            } |> ignore

    do
        table.Columns.Add(PageKit.switchColumn "On" "Enabled" "CanSwitch" "Name")
        table.Columns.Add(PageKit.textColumn "Name" "Name" 210.0 "")
        table.Columns.Add(PageKit.textColumn "Publisher" "Publisher" 160.0 "")
        table.Columns.Add(PageKit.textColumn "Starts from" "Source" 150.0 "")
        table.Columns.Add(PageKit.tagColumn "Advice" "Advice" 145.0 PageKit.adviceColor)
        table.Columns.Add(PageKit.textColumn "Memory" "Memory" 95.0 "MemoryBytes")
        table.Columns.Add(PageKit.textColumn "CPU" "Cpu" 70.0 "CpuFraction")
        table.Columns.Add(PageKit.textColumn "At last sign-in" "AtSignIn" 170.0 "SignInMilliseconds")
        table.Columns.Add(PageKit.textColumn "Added" "Added" 95.0 "AddedSort")
        table.Columns.Add(PageKit.wrapColumn "About" "Explanation" 320.0)
        table.Columns.Add(PageKit.textColumn "Command" "Command" 320.0 "")

        let heading =
            PageKit.heading "Startup"
                "Everything that starts when you sign in: Run keys, Startup folders, Store apps and sign-in tasks that Task Manager leaves out. Turning one off flips Windows' own switch, so nothing is deleted and you can turn it back on in Task Manager, Settings or Task Scheduler."
        let actions = PageKit.toolbar [scanButton; signInButton; cancelButton]
        let filters = PageKit.toolbar [search; filter; sort; summary]
        this.Content <- PageKit.layout [heading; actions; filters] status (PageKit.withEmpty table empty)

        PageKit.gridPathMenu table (function :? StartupRow as row -> Option.ofObj row.Item.ProgramPath | _ -> None) report
        scanButton.Click.Add(fun _ -> scan ())
        signInButton.Click.Add(fun _ -> checkSignIn ())
        cancelButton.Click.Add(fun _ -> scanCts |> Option.iter (fun cts -> cts.Cancel()))
        search.TextChanged.Add(fun _ -> rebuild ())
        filter.SelectionChanged.Add(fun _ -> rebuild ())
        sort.SelectionChanged.Add(fun _ -> rebuild ())
        refreshControls ()
        updateSummary ()

    /// Scans the first time the page is opened.
    member _.ScanIfNeeded() = if not scanned && not (scanning ()) then scan ()

    interface IDisposable with
        member _.Dispose() =
            disposed <- true
            scanCts |> Option.iter (fun cts -> cts.Cancel())
