namespace WindowsCleaner

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Avalonia.Controls
open Synthora.Controls
open Tidy.Core.Catalog
open Tidy.Core.Models
open Tidy.Core.WindowsCleanup

/// What the Windows leftovers page asks of Windows, so a test can stand in for it.
type DiskCleanupBackend =
    { /// The only Disk Cleanup handlers offered, from Tidy's catalog.
      Entries: WindowsCleanupEntry list
      /// Bytes a handler would free, or None when it isn't on this PC or can't say.
      Measure: string -> int64 option
      /// Runs a handler, reporting bytes freed so far. Returns what it freed, or why it failed.
      Purge: string -> (int64 -> unit) -> Result<int64, string> }

module DiskCleanupBackend =
    let windows () =
        let handlers = DiskCleanupHandlers()
        let volume = Path.GetPathRoot(Environment.SystemDirectory)
        { Entries = CleanupCatalog.Default.WindowsCleanup |> Seq.toList
          Measure = fun key ->
            let size = handlers.Measure(key, volume)
            if size.HasValue then Some size.Value else None
          Purge = fun key progress ->
            let error, freed = handlers.Purge(key, volume, Action<int64>(progress))
            match Option.ofObj error with
            | None -> Ok freed
            | Some reason -> Error reason }

    /// Disk Cleanup handlers are COM objects written for Disk Cleanup's own single-threaded
    /// apartment, so each call runs on a fresh STA thread, the way Tidy's helper runs them.
    let onSta (work: unit -> 'T) : Task<'T> =
        let source = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)
        let thread = Thread(ThreadStart(fun () ->
            try source.SetResult(work ())
            with ex -> source.SetException(ex)))
        thread.SetApartmentState(ApartmentState.STA)
        thread.IsBackground <- true
        thread.Start()
        source.Task

type CleanupRow(entry: WindowsCleanupEntry, selectionChanged: unit -> unit) =
    inherit ObservableRow()
    let mutable selected = false
    let mutable size: int64 option = None
    let mutable checkedOnce = false
    let mutable working = false
    let mutable status = ""

    member _.Entry = entry
    member _.Key = entry.Key
    member _.Name = entry.Name
    member _.Explanation = entry.Explanation
    member _.IsCheckFirst = entry.Safety = SafetyLevel.CheckFirst
    member _.Advice = if entry.Safety = SafetyLevel.Safe then "Safe to clean" else "Check first"
    member _.SizeBytes = size |> Option.defaultValue -1L
    member _.Size =
        if working then "Checking…"
        else
            match size with
            | Some bytes when bytes > 0L -> PageKit.formatBytes bytes
            | Some _ -> "Nothing to clean"
            | None -> if checkedOnce then "Not on this PC" else "Not checked"
    member _.CanSelect = not working && (size |> Option.exists (fun bytes -> bytes > 0L))
    member this.Selected
        with get () = selected
        and set (value: bool) =
            let next = value && this.CanSelect
            if next <> selected then
                selected <- next
                selectionChanged ()
            this.Notify("Selected")
    member _.Status = status
    member this.SetWorking(value: bool) =
        working <- value
        this.Notify("Size", "CanSelect")
    member this.SetSize(bytes: int64 option) =
        working <- false
        checkedOnce <- true
        size <- bytes
        if not this.CanSelect then selected <- false
        this.Notify("Size", "SizeBytes", "CanSelect", "Selected")
    member this.SetStatus(text: string) =
        status <- text
        this.Notify("Status")

/// Windows Update leftovers, Delivery Optimization files, the previous version of Windows, old
/// driver versions, upgrade logs and crash dumps. Windows' own Disk Cleanup handlers measure and
/// remove them, the same ones Disk Cleanup and Storage Sense run; Plumbyr passes them no paths.
type WindowsLeftoversView(writeToLog: string -> unit, ?backend: DiskCleanupBackend, ?dialogs: PageDialogs) as this =
    inherit UserControl()

    let backend = defaultArg backend (DiskCleanupBackend.windows ())
    let dialogs = defaultArg dialogs PageKit.dialogs
    let mutable rows: CleanupRow list = []
    let mutable measuring = false
    let mutable cleaning = false
    let mutable confirming = false
    let mutable stopRequested = false
    let mutable closeAfterClean: (unit -> unit) option = None
    /// The handler whose progress the status line shows; a late report from a finished one is dropped.
    let mutable purging = ""
    let mutable disposed = false

    let status = PageStatus("Check sizes to see what Windows' own cleanups would free. Nothing is selected for you.")
    let summary = PageKit.label ()
    let checkButton = PageKit.actionButton "Check sizes" "Primary"
    let cleanButton = PageKit.actionButton "Clean selected" "Error"
    let stopButton = PageKit.actionButton "Stop after current" ""
    let table = PageKit.grid ()

    let busy () = measuring || cleaning || confirming

    let report (message: string) =
        status.Text <- message
        writeToLog message

    let selected () = rows |> List.filter (fun r -> r.Selected && r.CanSelect)

    let refreshControls () =
        let chosen = selected ()
        checkButton.IsEnabled <- not (busy ())
        cleanButton.IsEnabled <- not (busy ()) && not chosen.IsEmpty
        cleanButton.Content <-
            if chosen.IsEmpty then "Clean selected"
            else sprintf "Clean %s (%s)" (PageKit.plural chosen.Length "item" "items") (PageKit.formatBytes (chosen |> List.sumBy (fun r -> r.SizeBytes)))
        stopButton.IsVisible <- measuring || cleaning
        stopButton.IsEnabled <- (measuring || cleaning) && not stopRequested
        status.Busy <- measuring || cleaning
        let found = rows |> List.filter (fun r -> r.SizeBytes > 0L)
        summary.Text <-
            if found.IsEmpty then ""
            else sprintf "%s can be cleaned, %s in all" (PageKit.plural found.Length "item" "items") (PageKit.formatBytes (found |> List.sumBy (fun r -> r.SizeBytes)))

    let finishTask () =
        stopRequested <- false
        if not disposed then refreshControls ()
        let close = closeAfterClean
        closeAfterClean <- None
        close |> Option.iter (fun close -> close ())

    let check () =
        if not (busy ()) && not disposed then
            measuring <- true
            stopRequested <- false
            refreshControls ()
            task {
                try
                    try
                        for row in rows do
                            if not stopRequested && not disposed then
                                row.SetWorking(true)
                                report (if row.Key = "Update Cleanup" then sprintf "Checking %s… this one can take a few minutes." row.Name else sprintf "Checking %s…" row.Name)
                                let! size = DiskCleanupBackend.onSta (fun () -> try backend.Measure row.Key with _ -> None)
                                row.SetSize(size)
                                refreshControls ()
                        let found = rows |> List.filter (fun r -> r.SizeBytes > 0L)
                        report (
                            if stopRequested then "Size check stopped."
                            elif found.IsEmpty then "Windows' cleanups found nothing to remove."
                            else sprintf "%s can be cleaned, %s in all. Read each note before you select it."
                                     (PageKit.plural found.Length "item" "items") (PageKit.formatBytes (found |> List.sumBy (fun r -> r.SizeBytes))))
                    with ex -> report ("[ERROR] Size check failed: " + ex.Message)
                finally
                    measuring <- false
                    for row in rows do
                        if row.Size = "Checking…" then row.SetWorking(false)
                    finishTask ()
            } |> ignore

    let clean () =
        let chosen = selected ()
        if chosen.IsEmpty then report "Check sizes, then select what to clean."
        elif not (busy ()) && not disposed then
            let checkFirst = chosen |> List.filter (fun r -> r.IsCheckFirst) |> List.map (fun r -> r.Name)
            let note =
                "Windows' own Disk Cleanup removes these, and they can't go to the Recycle Bin."
                + (if checkFirst.IsEmpty then "" else sprintf " Read the notes on %s: afterwards some things can't be undone." (String.Join(" and ", checkFirst)))
            let total = chosen |> List.sumBy (fun r -> r.SizeBytes)
            let prompt = sprintf "%s\n\n%s\n\nFrees about %s." (PageKit.bullets 12 (chosen |> List.map (fun r -> r.Name))) note (PageKit.formatBytes total)
            confirming <- true
            refreshControls ()
            task {
                try
                    let! approved =
                        task {
                            try return! dialogs.Confirm prompt (sprintf "Clean %s for good?" (PageKit.plural chosen.Length "item" "items"))
                            with ex ->
                                report ("[ERROR] Could not confirm the cleanup: " + ex.Message)
                                return false }
                    confirming <- false
                    if approved && not disposed then
                        cleaning <- true
                        stopRequested <- false
                        refreshControls ()
                        writeToLog "========== WINDOWS LEFTOVERS =========="
                        let mutable freed = 0L
                        let mutable failed = 0
                        for row in chosen do
                            if stopRequested || disposed then
                                row.SetStatus("Not run (stopped)")
                            else
                                row.SetStatus("Cleaning…")
                                report (sprintf "Cleaning %s…" row.Name)
                                purging <- row.Key
                                let progress (bytes: int64) =
                                    PageKit.onUi (fun () ->
                                        if not disposed && purging = row.Key then
                                            status.Text <- sprintf "Cleaning %s… %s" row.Name (PageKit.formatBytes bytes))
                                let! result =
                                    DiskCleanupBackend.onSta (fun () ->
                                        try backend.Purge row.Key progress
                                        with ex -> Error ex.Message)
                                purging <- ""
                                match result with
                                | Ok bytes ->
                                    freed <- freed + bytes
                                    row.SetSize(Some 0L)
                                    row.SetStatus(sprintf "✔ Freed %s" (PageKit.formatBytes bytes))
                                    writeToLog (sprintf "  ✔ %s: freed %s" row.Name (PageKit.formatBytes bytes))
                                | Error reason ->
                                    failed <- failed + 1
                                    row.SetStatus("⚠ " + reason)
                                    writeToLog (sprintf "  ⚠ %s: %s" row.Name reason)
                                refreshControls ()
                        CleaningHistory.GetInstance().SaveSession(
                            { Timestamp = DateTime.Now; BytesFreed = uint64 (max 0L freed)
                              FilesDeleted = 0; FoldersDeleted = 0; Errors = failed; Warnings = 0 })
                        report (sprintf "Windows cleanup finished: freed %s%s." (PageKit.formatBytes freed)
                                    (if failed > 0 then sprintf ", %d could not finish (see the Status column)" failed else ""))
                with ex -> report ("[ERROR] Windows cleanup failed: " + ex.Message)
                confirming <- false
                cleaning <- false
                finishTask ()
            } |> ignore

    do
        rows <- backend.Entries |> List.map (fun entry -> CleanupRow(entry, fun () -> refreshControls ()))
        table.ItemsSource <- List.toArray rows
        table.Columns.Add(PageKit.checkColumn "Clean" "Selected" "CanSelect")
        table.Columns.Add(PageKit.textColumn "Name" "Name" 220.0 "")
        table.Columns.Add(PageKit.textColumn "Size" "Size" 130.0 "SizeBytes")
        table.Columns.Add(PageKit.tagColumn "Advice" "Advice" 130.0 PageKit.adviceColor)
        table.Columns.Add(PageKit.textColumn "Status" "Status" 200.0 "")
        table.Columns.Add(PageKit.wrapColumn "About" "Explanation" 420.0)

        let heading =
            PageKit.heading "Windows leftovers"
                "Windows Update leftovers, Delivery Optimization files, your previous version of Windows, old driver versions, upgrade logs and crash dumps. Windows' own Disk Cleanup handlers, the ones Disk Cleanup and Storage Sense run, measure and remove them. What they remove can't go to the Recycle Bin."
        let actions = PageKit.toolbar [checkButton; cleanButton; stopButton; summary]
        this.Content <- PageKit.layout [heading; actions] status table

        checkButton.Click.Add(fun _ -> check ())
        cleanButton.Click.Add(fun _ -> clean ())
        stopButton.Click.Add(fun _ ->
            stopRequested <- true
            refreshControls ()
            report (if cleaning then "Stopping after the current cleanup finishes." else "Stopping after the current check finishes."))
        refreshControls ()

    member _.IsBusy = cleaning

    /// A cleanup Windows is running is finished first; closing then follows. A size check only
    /// reads, so it doesn't hold the window open.
    member _.TryClose(close: unit -> unit) =
        if cleaning then
            closeAfterClean <- Some close
            stopRequested <- true
            report "Plumbyr will close after the current Windows cleanup step finishes."
            false
        else true

    interface IDisposable with
        member _.Dispose() = disposed <- true
