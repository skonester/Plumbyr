namespace WindowsCleaner

open System
open System.Threading
open System.Threading.Tasks
open Avalonia.Controls
open Synthora.Controls
open Tidy.Core.Deletion
open Tidy.Core.Platform
open Tidy.Core.VirtualDisks

/// What the WSL & Docker page asks of Windows, so a test can stand in for it.
type VirtualDiskBackend =
    { /// WSL's own list of disks and Docker Desktop's disks; nothing starts or stops.
      Scan: unit -> VirtualDisk list
      RunningDistros: unit -> string list
      IsDockerRunning: unit -> bool
      /// Stops Docker Desktop and shuts WSL down, then compacts each disk found again by a fresh scan.
      Compact: string list -> IProgress<string> -> CancellationToken -> Task<CleanResult> }

module VirtualDiskBackend =
    let windows () =
        { Scan = fun () -> VirtualDiskScanner(UserLocations.Current()).Scan() |> Seq.toList
          RunningDistros = fun () -> Wsl.Running() |> Seq.toList
          IsDockerRunning = fun () -> RunningApps.AnyRunning([ "Docker Desktop" ])
          Compact = fun paths progress ct ->
            VirtualDiskCompactor(VirtualDiskScanner(UserLocations.Current())).CompactAsync(ResizeArray paths, progress, ct) }

type VirtualDiskRow(disk: VirtualDisk, selectionChanged: unit -> unit) =
    inherit ObservableRow()
    let mutable selected = false
    let mutable status = ""

    member _.Disk = disk
    member _.Name = disk.Name
    member _.Owner = if disk.Owner = VirtualDiskOwner.Docker then "Docker Desktop" else "Linux distro"
    member _.Path = disk.Path
    member _.FileBytes = disk.FileBytes
    member _.FileSize = PageKit.formatBytes disk.FileBytes
    member _.InUse = PageKit.formatBytes disk.Usage.InUseBytes
    member _.InUseBytes = disk.Usage.InUseBytes
    member _.ReclaimableBytes = disk.KnownReclaimableBytes
    member _.GivesBack =
        if disk.KnownReclaimableBytes > 0L then PageKit.formatBytes disk.KnownReclaimableBytes
        elif disk.IsWorthCompacting then "Shows after its trim"
        else "Already compact"
    member _.CanSelect = disk.IsWorthCompacting
    member this.Selected
        with get () = selected
        and set (value: bool) =
            let next = value && disk.IsWorthCompacting
            if next <> selected then
                selected <- next
                selectionChanged ()
            this.Notify("Selected")
    member _.Status = status
    member this.SetStatus(text: string) =
        status <- text
        this.Notify("Status")

/// The disk images of WSL distros and Docker Desktop. They grow as Linux writes and never
/// shrink by themselves; compacting gives the space back without changing anything inside.
type VirtualDisksView(writeToLog: string -> unit, ?backend: VirtualDiskBackend, ?dialogs: PageDialogs) as this =
    inherit UserControl()

    let backend = defaultArg backend (VirtualDiskBackend.windows ())
    let dialogs = defaultArg dialogs PageKit.dialogs
    let mutable rows: VirtualDiskRow list = []
    let mutable scanning = false
    let mutable compacting = false
    let mutable confirming = false
    let mutable closeAfterCompact: (unit -> unit) option = None
    let mutable scanned = false
    let mutable disposed = false

    let status = PageStatus("Scan to find WSL and Docker disk images.")
    let summary = PageKit.label ()
    let scanButton = PageKit.actionButton "Scan" "Primary"
    let compactButton = PageKit.actionButton "Compact selected" "Success"
    let table = PageKit.grid ()
    let empty = PageKit.emptyBox ""

    let busy () = scanning || compacting || confirming

    let report (message: string) =
        status.Text <- message
        writeToLog message

    let selected () = rows |> List.filter (fun r -> r.Selected && r.CanSelect)

    let refreshControls () =
        let chosen = selected ()
        scanButton.IsEnabled <- not (busy ())
        compactButton.IsEnabled <- not (busy ()) && not chosen.IsEmpty
        compactButton.Content <- if chosen.IsEmpty then "Compact selected" else sprintf "Compact %s" (PageKit.plural chosen.Length "disk" "disks")
        status.Busy <- scanning || compacting
        empty.IsVisible <- rows.IsEmpty
        empty.Text <-
            if scanning then "Scanning…"
            elif scanned then "No WSL or Docker disks on this PC, so there is nothing to compact."
            else "Select Scan to find WSL and Docker disk images."
        summary.Text <-
            if rows.IsEmpty then (if scanning then "Scanning…" elif scanned then "No WSL or Docker disks found." else "Not scanned yet.")
            else
                let known = rows |> List.sumBy (fun r -> r.ReclaimableBytes)
                sprintf "%s, %s on disk%s"
                    (PageKit.plural rows.Length "disk" "disks")
                    (PageKit.formatBytes (rows |> List.sumBy (fun r -> r.FileBytes)))
                    (if known > 0L then sprintf ", at least %s to give back" (PageKit.formatBytes known) else "")

    let show (disks: VirtualDisk list) =
        let previous = selected () |> List.map (fun r -> r.Path) |> Set.ofList
        rows <-
            disks
            |> List.sortByDescending (fun d -> d.ReclaimableBytes)
            |> List.map (fun disk ->
                let row = VirtualDiskRow(disk, fun () -> refreshControls ())
                if previous.Contains disk.Path then row.Selected <- true
                row)
        table.ItemsSource <- List.toArray rows
        refreshControls ()

    let scan () =
        if not (busy ()) && not disposed then
            scanning <- true
            refreshControls ()
            report "Reading WSL's list of distros and each disk's allocation table…"
            task {
                try
                    try
                        let! disks = PageKit.background backend.Scan
                        scanned <- true
                        show disks
                        let worth = disks |> List.filter (fun d -> d.IsWorthCompacting) |> List.length
                        report (sprintf "Found %s; %d worth compacting." (PageKit.plural disks.Length "WSL or Docker disk" "WSL or Docker disks") worth)
                    with ex -> report ("[ERROR] Disk scan failed: " + ex.Message)
                finally
                    scanning <- false
                    if not disposed then refreshControls ()
            } |> ignore

    let compact () =
        let chosen = selected ()
        if chosen.IsEmpty then report "Select the disks to compact first."
        elif not (busy ()) && not disposed then
            confirming <- true
            refreshControls ()
            task {
                try
                    let! distros, dockerRunning =
                        PageKit.background (fun () ->
                            (try backend.RunningDistros () with _ -> []),
                            (try backend.IsDockerRunning () with _ -> false))
                    let stops =
                        [ if not distros.IsEmpty then sprintf "running Linux distros stop (%s)" (String.Join(", ", distros))
                          if dockerRunning then "Docker Desktop quits" ]
                    let what =
                        if stops.IsEmpty then "WSL shuts down while Plumbyr compacts."
                        else sprintf "WSL shuts down while Plumbyr compacts: %s. Save your work in them first." (String.Join(", and ", stops))
                    let trimmed =
                        if chosen |> List.exists (fun r -> r.ReclaimableBytes = 0L) then " Docker's data disk is trimmed first, so what it gives back shows afterwards." else ""
                    let total = chosen |> List.sumBy (fun r -> r.ReclaimableBytes)
                    let prompt =
                        sprintf "%s\n\n%s Nothing inside the disks changes. A large disk can take a few minutes.%s\n\n%s"
                            (PageKit.bullets 10 (chosen |> List.map (fun r -> r.Name)))
                            what trimmed
                            (if total > 0L then sprintf "Gives back at least %s." (PageKit.formatBytes total) else "Gives back what the disks no longer use.")
                    let! approved =
                        task {
                            try return! dialogs.Confirm prompt (sprintf "Compact %s?" (PageKit.plural chosen.Length "disk" "disks"))
                            with ex ->
                                report ("[ERROR] Could not confirm compaction: " + ex.Message)
                                return false }
                    confirming <- false
                    if approved && not disposed then
                        compacting <- true
                        refreshControls ()
                        writeToLog (sprintf "========== COMPACT %d DISK(S) ==========" chosen.Length)
                        for row in chosen do row.SetStatus("Waiting…")
                        // Created on the UI thread, so each step reported comes back here.
                        // A step reported just as compacting ends is dropped rather than shown over the result.
                        let progress = Progress<string>(fun step -> if not disposed && compacting then report step)
                        let! result =
                            PageKit.backgroundTask (fun () ->
                                backend.Compact (chosen |> List.map (fun r -> r.Path)) progress CancellationToken.None)
                        let failures = result.Failures |> Seq.toList
                        for row in chosen do
                            match failures |> List.tryFind (fun f -> PathUtil.AreSame(f.Path, row.Path)) with
                            | Some failure -> row.SetStatus("⚠ " + failure.Reason)
                            | None when result.Removed |> Seq.exists (fun p -> PathUtil.AreSame(p, row.Path)) -> row.SetStatus("✔ Compacted")
                            | None -> row.SetStatus("")
                        for failure in failures do writeToLog (sprintf "  ⚠ %s: %s" failure.Path failure.Reason)
                        CleaningHistory.GetInstance().SaveSession(
                            { Timestamp = DateTime.Now; BytesFreed = uint64 (max 0L result.FreedBytes)
                              FilesDeleted = 0; FoldersDeleted = 0; Errors = failures.Length; Warnings = 0 })
                        report (sprintf "Compacted %s and gave back %s.%s"
                                    (PageKit.plural result.Removed.Count "disk" "disks")
                                    (PageKit.formatBytes result.FreedBytes)
                                    (if failures.IsEmpty then "" else sprintf " %d could not be compacted; see the Status column." failures.Length))
                        compacting <- false
                        if not disposed then
                            let! disks = PageKit.background (fun () -> try backend.Scan () with _ -> rows |> List.map (fun r -> r.Disk))
                            show disks
                            // The rescan replaced the rows; keep each disk's result visible.
                            for row in rows do
                                match failures |> List.tryFind (fun f -> PathUtil.AreSame(f.Path, row.Path)) with
                                | Some failure -> row.SetStatus("⚠ " + failure.Reason)
                                | None when result.Removed |> Seq.exists (fun p -> PathUtil.AreSame(p, row.Path)) -> row.SetStatus("✔ Compacted")
                                | None -> ()
                with ex -> report ("[ERROR] Compaction failed: " + ex.Message)
                confirming <- false
                compacting <- false
                if not disposed then refreshControls ()
                let close = closeAfterCompact
                closeAfterCompact <- None
                close |> Option.iter (fun close -> close ())
            } |> ignore

    do
        table.Columns.Add(PageKit.checkColumn "Compact" "Selected" "CanSelect")
        table.Columns.Add(PageKit.textColumn "Name" "Name" 200.0 "")
        table.Columns.Add(PageKit.textColumn "Belongs to" "Owner" 130.0 "")
        table.Columns.Add(PageKit.textColumn "On disk" "FileSize" 100.0 "FileBytes")
        table.Columns.Add(PageKit.textColumn "In use" "InUse" 100.0 "InUseBytes")
        table.Columns.Add(PageKit.textColumn "Gives back" "GivesBack" 150.0 "ReclaimableBytes")
        table.Columns.Add(PageKit.textColumn "Status" "Status" 220.0 "")
        table.Columns.Add(PageKit.textColumn "Disk image" "Path" 480.0 "")

        let heading =
            PageKit.heading "WSL & Docker"
                "The disk images of your WSL distros and Docker Desktop grow as Linux writes and never shrink by themselves. Plumbyr reads each disk's block table to show what compacting gives back, without starting or stopping anything. Compacting stops Docker Desktop and shuts WSL down first; nothing inside the disks changes."
        let actions = PageKit.toolbar [scanButton; compactButton; summary]
        this.Content <- PageKit.layout [heading; actions] status (PageKit.withEmpty table empty)

        PageKit.gridPathMenu table (function :? VirtualDiskRow as row -> Some row.Path | _ -> None) report
        scanButton.Click.Add(fun _ -> scan ())
        compactButton.Click.Add(fun _ -> compact ())
        refreshControls ()

    member _.ScanIfNeeded() = if not scanned && not (busy ()) then scan ()

    member _.IsBusy = compacting

    /// A disk being compacted is finished first; closing then follows.
    member _.TryClose(close: unit -> unit) =
        if compacting then
            closeAfterCompact <- Some close
            report "Plumbyr will close once compacting finishes."
            false
        else true

    interface IDisposable with
        member _.Dispose() = disposed <- true
