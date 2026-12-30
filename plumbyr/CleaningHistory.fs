namespace WindowsCleaner

open System
open System.IO
open System.Collections.Generic
open System.Globalization
open Serilog

/// One cleanup per line: the time as DateTime.ToBinary, then bytes, files, folders, errors and
/// warnings, separated by "|".
module private HistoryLine =
    let write (s: CleaningSession) =
        String.Join("|", [| for value in [ box (s.Timestamp.ToBinary()); box s.BytesFreed; box s.FilesDeleted; box s.FoldersDeleted; box s.Errors; box s.Warnings ] ->
                                Convert.ToString(value, CultureInfo.InvariantCulture) |])

    let read (line: string) =
        try
            let parts = line.Split('|')
            if parts.Length <> 6 then None
            else
                let count index = Int32.Parse(parts.[index], CultureInfo.InvariantCulture)
                Some { Timestamp = DateTime.FromBinary(Int64.Parse(parts.[0], CultureInfo.InvariantCulture))
                       BytesFreed = UInt64.Parse(parts.[1], CultureInfo.InvariantCulture)
                       FilesDeleted = count 2
                       FoldersDeleted = count 3
                       Errors = count 4
                       Warnings = count 5 }
        with :? FormatException | :? OverflowException | :? ArgumentException -> None

type CleaningHistory() =
    let mutable databasePath = ""
    // Cleanups add sessions on a worker while the Dashboard reads them: lock it for both.
    let sessions = List<CleaningSession>()
    
    static let instance = CleaningHistory()
    static member GetInstance() = instance

    member _.Initialize(path: string) =
        lock sessions (fun () ->
            databasePath <- path
            sessions.Clear()
            try
                if File.Exists path then
                    let mutable damaged = 0
                    for line in File.ReadAllLines path do
                        if not (String.IsNullOrWhiteSpace line) then
                            match HistoryLine.read line with
                            | Some session -> sessions.Add session
                            | None -> damaged <- damaged + 1
                    if damaged > 0 then Log.Warning("Skipped {Count} damaged lines in {Path}", damaged, path)
            with ex -> Log.Warning(ex, "Could not read the cleanup history from {Path}", path))

    /// Adds the session's line to the end of the file. What is already there is never written
    /// again, so neither a crash here nor a second Plumbyr can lose it.
    member _.SaveSession(session: CleaningSession) =
        lock sessions (fun () ->
            sessions.Add(session)
            try
                use file = new FileStream(databasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)
                // A crash can leave the last line unfinished; keep this one apart from it.
                let unfinished = file.Length > 0L && (file.Seek(-1L, SeekOrigin.End) |> ignore; file.ReadByte() <> int '\n')
                file.Seek(0L, SeekOrigin.End) |> ignore
                let line = (if unfinished then "\r\n" else "") + HistoryLine.write session + "\r\n"
                file.Write(Text.Encoding.UTF8.GetBytes line)
                file.Flush true
            with ex -> Log.Warning(ex, "Could not save the cleanup history to {Path}", databasePath))

    member private this.AggregateSessions(startTime: DateTime, endTime: DateTime) =
        let filtered = lock sessions (fun () -> sessions |> Seq.filter (fun s -> s.Timestamp >= startTime && s.Timestamp <= endTime) |> Seq.toArray)
        {
            TotalBytesFreed = filtered |> Seq.sumBy (fun s -> s.BytesFreed)
            TotalFilesDeleted = filtered |> Seq.sumBy (fun s -> s.FilesDeleted)
            TotalFoldersDeleted = filtered |> Seq.sumBy (fun s -> s.FoldersDeleted)
            TotalErrors = filtered |> Seq.sumBy (fun s -> s.Errors)
            TotalWarnings = filtered |> Seq.sumBy (fun s -> s.Warnings)
            SessionCount = filtered |> Seq.length
        }

    member this.GetStats24Hours() = this.AggregateSessions(DateTime.Now.AddDays(-1.0), DateTime.Now)
    member this.GetStats7Days() = this.AggregateSessions(DateTime.Now.AddDays(-7.0), DateTime.Now)
    member this.GetStats31Days() = this.AggregateSessions(DateTime.Now.AddDays(-31.0), DateTime.Now)
    member this.GetStatsOverall() = this.AggregateSessions(DateTime.MinValue, DateTime.MaxValue)

    member this.GetRecentSessions(count: int) =
        lock sessions (fun () ->
            sessions
            |> Seq.sortByDescending (fun s -> s.Timestamp)
            |> Seq.truncate count
            |> Seq.toList)
