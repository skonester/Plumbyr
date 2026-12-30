namespace WindowsCleaner

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Avalonia.Controls
open Synthora.Controls
open Tidy.Core.Apps
open Tidy.Core.Models
open Tidy.Core.Platform

/// What the Installed apps page asks of Windows, so a test can stand in for it.
type AppsBackend =
    { /// The removable apps, and whether Windows keeps the launch history "not opened in 90 days" needs.
      Scan: CancellationToken -> InstalledApp list * bool
      /// Removes one app the way Windows does: Store apps through the package manager, desktop apps by their own uninstaller.
      Remove: InstalledApp -> Task<AppRemovalResult>
      /// Opens the Windows Settings page with the launch history switch.
      OpenLaunchHistorySetting: unit -> unit }

module AppsBackend =
    let windows () =
        let remover = AppRemover(AppCatalog.Default)
        { Scan = fun ct ->
            let scanner = AppScanner(UserLocations.Current(), AppCatalog.Default, ResolveIcons = false)
            scanner.Scan(ct) |> Seq.toList, AppScanner.IsLaunchTrackingEnabled()
          Remove = fun app -> remover.RemoveAsync(app, CancellationToken.None)
          // By address: Windows 11 has renamed this page, so directions to it go out of date.
          OpenLaunchHistorySetting = fun () ->
            use _ = Process.Start(ProcessStartInfo("ms-settings:privacy-general", UseShellExecute = true))
            () }

type AppRow(app: InstalledApp, selectionChanged: unit -> unit) =
    inherit ObservableRow()
    let mutable selected = false
    let mutable removed = false
    let mutable working = false
    let mutable status = ""

    static member UnusedDays = 90

    member _.App = app
    member _.Name = app.Name
    member _.Publisher = if String.IsNullOrWhiteSpace app.Publisher then "—" else app.Publisher
    member _.Kind = if app.Kind = AppKind.Store then "Store app" else "Desktop app"
    member _.Version = if String.IsNullOrWhiteSpace app.Version then "—" else app.Version
    member _.SizeBytes = app.SizeBytes
    member _.Size = if app.SizeBytes > 0L then PageKit.formatBytes app.SizeBytes else ""
    member _.Usage =
        if app.IsRunning then "Open now"
        elif app.LastUsedUtc.HasValue then "Last opened " + PageKit.age app.LastUsedUtc.Value DateTime.UtcNow
        else "No launch recorded"
    member _.LastUsedSort =
        if app.IsRunning then DateTime.MaxValue
        elif app.LastUsedUtc.HasValue then app.LastUsedUtc.Value
        else DateTime.MinValue
    member _.Installed = PageKit.localDate app.InstalledUtc
    member _.InstalledSort = if app.InstalledUtc.HasValue then app.InstalledUtc.Value else DateTime.MinValue
    member _.IsSafeExtra = app.Safety.HasValue && app.Safety.Value = SafetyLevel.Safe
    member _.Advice =
        if not app.Safety.HasValue then ""
        elif app.Safety.Value = SafetyLevel.Safe then "Safe to remove"
        else "Check first"
    member _.Explanation = if isNull app.Preinstalled then "" else app.Preinstalled.Explanation
    member _.IsUnused = app.IsUnusedFor(AppRow.UnusedDays, DateTime.UtcNow)

    member this.Selected
        with get () = selected
        and set (value: bool) =
            let next = value && not removed && not working
            if next <> selected then
                selected <- next
                selectionChanged ()
            this.Notify("Selected")
    member _.CanSelect = not removed && not working
    member _.IsRemoved = removed
    member _.Status = status
    member this.Begin() =
        working <- true
        status <- "Uninstalling…"
        this.Notify("CanSelect", "Status")
    member this.Finish(wasRemoved: bool, message: string) =
        working <- false
        removed <- wasRemoved
        status <- message
        if wasRemoved then selected <- false
        this.Notify("CanSelect", "Selected", "Status")
    member this.Skip(message: string) =
        status <- message
        this.Notify("Status")

/// Preinstalled extras and apps that go unused. Removing an app can't be undone from the
/// Recycle Bin, so nothing here is selected for you and every removal is confirmed first.
type InstalledAppsView(writeToLog: string -> unit, ?backend: AppsBackend, ?dialogs: PageDialogs) as this =
    inherit UserControl()

    let backend = defaultArg backend (AppsBackend.windows ())
    let dialogs = defaultArg dialogs PageKit.dialogs
    let mutable rows: AppRow list = []
    let mutable trackingEnabled = true
    let mutable scanCts: CancellationTokenSource option = None
    let mutable removing = false
    let mutable stopRequested = false
    let mutable closeAfterRemoval: (unit -> unit) option = None
    let mutable scanned = false
    let mutable disposed = false

    let status = PageStatus("Scan to list the apps you can remove.")
    let summary = PageKit.label ()
    let selection = PageKit.label ()
    let search = PageKit.searchBox "Search apps and publishers…"
    let filter = PageKit.choice [| "All apps"; "Preinstalled extras"; sprintf "Not opened in %d days" AppRow.UnusedDays |]
    let sort = PageKit.choice [| "Largest"; "Least recently used"; "Name" |]
    let scanButton = PageKit.actionButton "Scan" "Primary"
    let safeButton = PageKit.actionButton "Select safe extras" ""
    let clearButton = PageKit.actionButton "Clear selection" ""
    let removeButton = PageKit.actionButton "Uninstall selected" "Error"
    let stopButton = PageKit.actionButton "Stop after current" ""
    let table = PageKit.grid ()
    let empty = PageKit.emptyBox ""
    // Only with the filter that needs the launch history; nothing else on the page does.
    let historyButton = PageKit.actionButton "Open the Windows setting" ""
    let mutable shownCount = 0

    let scanning () = scanCts.IsSome
    let busy () = scanning () || removing

    let report (message: string) =
        status.Text <- message
        writeToLog message

    let selected () = rows |> List.filter (fun r -> r.Selected && r.CanSelect)
    let remaining () = rows |> List.filter (fun r -> not r.IsRemoved)

    let historyMissing () = scanned && filter.SelectedIndex = 2 && not trackingEnabled

    let updateEmpty () =
        historyButton.IsVisible <- historyMissing ()
        empty.IsVisible <- (shownCount = 0)
        empty.Text <-
            if scanning () then "Scanning…"
            elif not scanned then "Select Scan to list the apps you can remove."
            elif rows.IsEmpty then "No removable apps found."
            elif historyMissing () then
                "Windows isn't recording which apps you open, so Plumbyr can't tell which are unused.\nTo use this filter, turn on the switch to improve Start and search results. Windows records from then on."
            else "Nothing matches. Clear the search or choose All apps."

    let refreshControls () =
        updateEmpty ()
        let chosen = selected ()
        scanButton.IsEnabled <- not (busy ())
        safeButton.IsEnabled <- not (busy ()) && rows |> List.exists (fun r -> r.IsSafeExtra && r.CanSelect)
        clearButton.IsEnabled <- not (busy ()) && not chosen.IsEmpty
        removeButton.IsEnabled <- not (busy ()) && not chosen.IsEmpty
        removeButton.Content <- if chosen.IsEmpty then "Uninstall selected" else sprintf "Uninstall %s" (PageKit.plural chosen.Length "app" "apps")
        stopButton.IsEnabled <- removing && not stopRequested
        stopButton.IsVisible <- removing
        status.Busy <- busy ()
        selection.Text <-
            if chosen.IsEmpty then ""
            else sprintf "Selected: %d, about %s" chosen.Length (PageKit.formatBytes (chosen |> List.sumBy (fun r -> r.SizeBytes)))

    let updateSummary () =
        let apps = remaining ()
        if apps.IsEmpty then
            summary.Text <- if scanning () then "Scanning…" elif scanned then "No removable apps found." else "Not scanned yet."
        else
            let extras = apps |> List.filter (fun r -> not (String.IsNullOrEmpty r.Advice)) |> List.length
            let unused = if trackingEnabled then apps |> List.filter (fun r -> r.IsUnused) |> List.length else 0
            let parts =
                [ PageKit.plural apps.Length "app" "apps"
                  if extras > 0 then PageKit.plural extras "preinstalled extra" "preinstalled extras"
                  if unused > 0 then sprintf "%d not opened in %d days" unused AppRow.UnusedDays ]
            summary.Text <- String.Join(" · ", parts)

    let rebuild () =
        let query = if isNull search.Text then "" else search.Text.Trim()
        let shown =
            rows
            |> List.filter (fun row ->
                match filter.SelectedIndex with
                | 1 -> not (String.IsNullOrEmpty row.Advice)
                | 2 -> trackingEnabled && row.IsUnused
                | _ -> true)
            |> List.filter (fun row ->
                query = "" ||
                row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                row.App.Publisher.Contains(query, StringComparison.CurrentCultureIgnoreCase))
        let byName = StringComparer.CurrentCultureIgnoreCase
        let ordered =
            match sort.SelectedIndex with
            | 1 -> shown |> List.sortWith (fun a b -> match compare a.LastUsedSort b.LastUsedSort with 0 -> byName.Compare(a.Name, b.Name) | c -> c)
            | 2 -> shown |> List.sortWith (fun a b -> byName.Compare(a.Name, b.Name))
            | _ -> shown |> List.sortWith (fun a b -> match compare b.SizeBytes a.SizeBytes with 0 -> byName.Compare(a.Name, b.Name) | c -> c)
        table.ItemsSource <- List.toArray ordered
        shownCount <- ordered.Length
        updateEmpty ()
        updateSummary ()

    let scan () =
        if not (busy ()) && not disposed then
            let cts = new CancellationTokenSource()
            scanCts <- Some cts
            refreshControls ()
            report "Scanning Store apps and the programs listed in Settings > Apps…"
            task {
                try
                    try
                        let! apps, tracking = PageKit.background (fun () -> backend.Scan cts.Token)
                        trackingEnabled <- tracking
                        rows <- apps |> List.map (fun app -> AppRow(app, fun () -> refreshControls ()))
                        scanned <- true
                        rebuild ()
                        report (sprintf "Found %s you can remove. Runtimes, drivers, codecs and the Store's own parts are never listed."
                                    (PageKit.plural apps.Length "app" "apps"))
                    with
                    | :? OperationCanceledException -> report "App scan cancelled."
                    | ex -> report ("[ERROR] App scan failed: " + ex.Message)
                finally
                    scanCts <- None
                    cts.Dispose()
                    if not disposed then
                        refreshControls ()
                        updateSummary ()
            } |> ignore

    let removeOne (row: AppRow) = task {
        let! result =
            PageKit.backgroundTask (fun () -> task {
                try return! backend.Remove row.App
                with ex -> return AppRemovalResult(row.App, false, ex.Message) })
        return result }

    let uninstall () =
        let chosen = selected ()
        if chosen.IsEmpty then report "Select the apps to uninstall first."
        elif not (busy ()) && not disposed then
            let store = chosen |> List.filter (fun r -> r.App.Kind = AppKind.Store) |> List.length
            let desktop = chosen.Length - store
            let notes =
                [ "Uninstalled apps can't go to the Recycle Bin."
                  if store > 0 then "Store apps are removed for your account. You can reinstall them from the Microsoft Store."
                  if desktop > 0 then "Each desktop app opens its own uninstaller, one at a time, the same one Settings > Apps runs. Finish each one before the next starts." ]
            let prompt =
                sprintf "%s\n\n%s\n\nFrees about %s."
                    (PageKit.bullets 12 (chosen |> List.map (fun r -> r.Name)))
                    (String.Join(" ", notes))
                    (PageKit.formatBytes (chosen |> List.sumBy (fun r -> r.SizeBytes)))
            removing <- true
            stopRequested <- false
            refreshControls ()
            task {
                try
                    let! approved =
                        task {
                            try return! dialogs.Confirm prompt (sprintf "Uninstall %s?" (PageKit.plural chosen.Length "app" "apps"))
                            with ex ->
                                report ("[ERROR] Could not confirm the removal: " + ex.Message)
                                return false }
                    if approved && not disposed then
                        writeToLog (sprintf "========== UNINSTALL %d APP(S) ==========" chosen.Length)
                        let mutable removedCount = 0
                        let mutable freed = 0L
                        let failures = ResizeArray<string>()
                        for index, row in List.indexed chosen do
                            if stopRequested || disposed then
                                row.Skip("Not run (stopped)")
                            else
                                report (sprintf "Uninstalling %d of %d: %s…" (index + 1) chosen.Length row.Name)
                                row.Begin()
                                let! result = removeOne row
                                if result.Removed then
                                    removedCount <- removedCount + 1
                                    freed <- freed + row.SizeBytes
                                    row.Finish(true, "✔ Uninstalled")
                                    writeToLog (sprintf "  ✔ %s uninstalled" row.Name)
                                else
                                    let reason = if String.IsNullOrWhiteSpace result.Problem then "It is still installed." else result.Problem
                                    failures.Add(sprintf "%s: %s" row.Name reason)
                                    row.Finish(false, "⚠ " + reason)
                                    writeToLog (sprintf "  ⚠ %s: %s" row.Name reason)
                                refreshControls ()
                        let headline =
                            if removedCount = 0 then "Nothing was uninstalled."
                            else sprintf "Uninstalled %s, freeing about %s." (PageKit.plural removedCount "app" "apps") (PageKit.formatBytes freed)
                        report (headline + (if failures.Count > 0 then sprintf " %d left installed; see the Status column." failures.Count else ""))
                        updateSummary ()
                        if failures.Count > 0 && not disposed && closeAfterRemoval.IsNone then
                            do! dialogs.Inform (headline + "\n\n" + PageKit.bullets 10 (List.ofSeq failures)) "Some apps were left installed" IconType.Warning
                finally
                    removing <- false
                    stopRequested <- false
                    if not disposed then refreshControls ()
                    let close = closeAfterRemoval
                    closeAfterRemoval <- None
                    close |> Option.iter (fun close -> close ())
            } |> ignore

    do
        table.Columns.Add(PageKit.checkColumn "Remove" "Selected" "CanSelect")
        table.Columns.Add(PageKit.textColumn "Name" "Name" 230.0 "")
        table.Columns.Add(PageKit.textColumn "Publisher" "Publisher" 170.0 "")
        table.Columns.Add(PageKit.textColumn "Kind" "Kind" 100.0 "")
        table.Columns.Add(PageKit.textColumn "Size" "Size" 90.0 "SizeBytes")
        table.Columns.Add(PageKit.textColumn "Last used" "Usage" 170.0 "LastUsedSort")
        table.Columns.Add(PageKit.textColumn "Installed" "Installed" 95.0 "InstalledSort")
        table.Columns.Add(PageKit.tagColumn "Advice" "Advice" 140.0 PageKit.adviceColor)
        table.Columns.Add(PageKit.textColumn "Status" "Status" 190.0 "")
        table.Columns.Add(PageKit.wrapColumn "About" "Explanation" 320.0)
        table.Columns.Add(PageKit.textColumn "Version" "Version" 110.0 "")

        let heading =
            PageKit.heading "Installed apps"
                "Preinstalled extras that came with Windows or your PC, and apps you haven't opened in a while. Store apps are removed for your account; desktop apps run their own uninstaller. Nothing is selected for you."
        let actions = PageKit.toolbar [scanButton; safeButton; clearButton; removeButton; stopButton; selection]
        let filters = PageKit.toolbar [search; filter; sort; historyButton; summary]
        this.Content <- PageKit.layout [heading; actions; filters] status (PageKit.withEmpty table empty)

        scanButton.Click.Add(fun _ -> scan ())
        safeButton.Click.Add(fun _ ->
            for row in rows do
                if row.IsSafeExtra && row.CanSelect then row.Selected <- true
            refreshControls ())
        clearButton.Click.Add(fun _ ->
            for row in rows do row.Selected <- false
            refreshControls ())
        removeButton.Click.Add(fun _ -> uninstall ())
        historyButton.Click.Add(fun _ ->
            try backend.OpenLaunchHistorySetting()
            with ex -> report ("[ERROR] Could not open Windows Settings: " + ex.Message))
        stopButton.Click.Add(fun _ ->
            stopRequested <- true
            refreshControls ()
            report "Stopping after the current uninstaller finishes.")
        search.TextChanged.Add(fun _ -> rebuild ())
        filter.SelectionChanged.Add(fun _ -> rebuild ())
        sort.SelectionChanged.Add(fun _ -> rebuild ())
        refreshControls ()
        updateSummary ()

    member _.ScanIfNeeded() = if not scanned && not (busy ()) then scan ()

    member _.IsBusy = removing

    /// Closing waits for the uninstaller that is running; the rest are skipped.
    member _.TryClose(close: unit -> unit) =
        if removing then
            closeAfterRemoval <- Some close
            stopRequested <- true
            report "Plumbyr will close after the current uninstaller finishes."
            false
        else true

    interface IDisposable with
        member _.Dispose() =
            disposed <- true
            scanCts |> Option.iter (fun cts -> cts.Cancel())
