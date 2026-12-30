namespace WindowsCleaner

open System
open System.IO
open System.Collections.Generic
open System.IO.Enumeration
open System.Threading
open Serilog

/// Everything found under one rule path. Folders come before the folders inside them.
type private FolderContents =
    { Files: ResizeArray<struct (string * int64)>
      Folders: ResizeArray<string>
      /// Folders that couldn't be read, or not completely.
      mutable Unreadable: int }

type ScanEngine() =
    let mutable detectedApps = List<string>()
    let mutable stats = { BytesFreed = 0uL; FilesDeleted = 0; FoldersDeleted = 0; Errors = 0; Warnings = 0 }
    
    let onFileProcessed = Event<string>()
    /// Folders and files that belong to Windows Update Medic and Defender. A whole name in the
    /// path has to match, with or without an extension: a file that merely mentions one is not theirs.
    let exclusions = [ "waasmedic"; "Windows Defender"; "Windows Defender Advanced Threat Protection" ]
    let isExcludedName (segment: string) =
        exclusions |> List.exists (fun name ->
            segment.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            && (segment.Length = name.Length || segment.[name.Length] = '.'))
    let isExcluded (path: string) = path.Split('\\', '/') |> Array.exists isExcludedName

    let hasWildcard (path: string) =
        not (String.IsNullOrWhiteSpace path) && (path.Contains("*") || path.Contains("?"))

    /// Lists one folder: hidden and system entries included, links left out.
    let folderOptions =
        EnumerationOptions(
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            MatchType = MatchType.Win32)

    let expandWildcardPath (path: string) =
        let normalized = path.Replace("/", "\\")
        if not (hasWildcard normalized) then [ normalized ]
        else
            let parts = normalized.Split([| '\\' |], StringSplitOptions.RemoveEmptyEntries)
            let root =
                let rootPart = Path.GetPathRoot(normalized)
                if String.IsNullOrWhiteSpace(rootPart) then "" else rootPart.TrimEnd('\\')
            let startIndex = if String.IsNullOrWhiteSpace(root) then 0 else 1
            let rec walk bases index =
                if index >= parts.Length then bases
                else
                    let part = parts.[index]
                    let next =
                        bases
                        |> List.collect (fun basePath ->
                            try
                                if part.Contains("*") || part.Contains("?") then
                                    if Directory.Exists(basePath) then
                                        // Links are skipped: a wildcard names folders kept here.
                                        Directory.GetDirectories(basePath, part, folderOptions)
                                        |> Array.toList
                                    else []
                                else
                                    [ Path.Combine(basePath, part) ]
                            with ex ->
                                Log.Warning("Could not look for {Pattern} in {Path}: {Reason}", part, basePath, ex.Message)
                                [])
                    walk next (index + 1)
            let initial =
                if String.IsNullOrWhiteSpace(root) then [ "" ] else [ root ]
            walk initial startIndex

    let isLink (path: string) =
        try File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) with _ -> false

    /// Walks a rule path without following links. A rule path that is itself a junction (a
    /// cache moved to another drive, say) is still walked, but a junction or symbolic link
    /// inside it can point anywhere, so its contents are neither measured nor deleted. A folder
    /// that can't be read is counted and logged, and the rest is still walked.
    let walk (root: string) recursive (ct: CancellationToken) =
        let contents = { Files = ResizeArray(); Folders = ResizeArray(); Unreadable = 0 }
        let pending = Stack<string>()
        // Excluded folders are never entered, so below the root each entry's own name is enough.
        if not (isExcluded root) then pending.Push(root)
        while pending.Count > 0 && not ct.IsCancellationRequested do
            let folder = pending.Pop()
            try
                let entries =
                    FileSystemEnumerable<struct (string * int64 * bool)>(
                        folder,
                        (fun entry -> struct (entry.ToFullPath(), entry.Length, entry.IsDirectory)),
                        folderOptions)
                for struct (path, length, isFolder) in entries do
                    let name = Path.GetFileName path
                    if not (isExcludedName name) then
                        if isFolder then
                            contents.Folders.Add(path)
                            if recursive then pending.Push(path)
                        elif not (CleanTargets.isProtectedEventLog name) then
                            contents.Files.Add(struct (path, length))
            with
            | :? DirectoryNotFoundException -> () // Deleted since its parent was listed.
            | ex ->
                contents.Unreadable <- contents.Unreadable + 1
                Log.Warning("Could not read all of {Path}: {Reason}", folder, ex.Message)
        contents

    let analyzePath (ct: CancellationToken) (target: CleanTarget) =
        let paths = expandWildcardPath (Environment.ExpandEnvironmentVariables(target.Path))
        let mutable exists = false
        let mutable bytes = 0uL
        let mutable files = 0
        let mutable folders = 0
        let mutable unreadable = 0
        let mutable error: string option = None

        for path in paths do
            try
                if Directory.Exists(path) then
                    exists <- true
                    let contents = walk path target.IsRecursive ct
                    files <- files + contents.Files.Count
                    folders <- folders + contents.Folders.Count
                    for struct (_, length) in contents.Files do bytes <- bytes + uint64 length
                    unreadable <- unreadable + contents.Unreadable
                elif File.Exists(path) then
                    exists <- true
                    files <- files + 1
                    try bytes <- bytes + uint64 (FileInfo(path).Length) with ex -> error <- Some ex.Message
            with ex ->
                error <- Some ex.Message

        if unreadable > 0 then error <- Some (sprintf "%d folder(s) couldn't be read" unreadable)
        { Target = target; Exists = exists; EstimatedBytes = bytes; FileCount = files; FolderCount = folders; Error = error }

    member this.OnFileProcessed = onFileProcessed.Publish

    member this.DetectApplications() =
        detectedApps.Clear()
        let targets = CleanTargets.getAllTargets()
        Log.Information("Scanning {Count} target definitions...", targets.Length)
        for result in this.AnalyzeTargets(targets) do
            if result.Exists then
                detectedApps.Add(result.Target.Name)
                Log.Information("[{Source}] DETECTED: {Name} ({Bytes} bytes)", result.Target.SourceFile, result.Target.Name, result.EstimatedBytes)
                onFileProcessed.Trigger(sprintf "[%s] DETECTED: %s (%d files, %d bytes)" result.Target.SourceFile result.Target.Name result.FileCount result.EstimatedBytes)
        Log.Information("Analysis finished. Found {Count} items to clean.", detectedApps.Count)

    member this.GetDetectedApps() = List.ofSeq detectedApps

    member this.AnalyzeTargets(targets: CleanTarget list, ?ct: CancellationToken) : ScanTargetResult list =
        targets
        |> List.map (analyzePath (defaultArg ct CancellationToken.None))

    member this.AnalyzeAll() : ScanTargetResult list =
        this.AnalyzeTargets(CleanTargets.getAllTargets())

    member this.CleanAll() =
        this.CleanTargets(CleanTargets.getAllTargets())

    /// Deletes the targets' files. Cancelling stops before the next file; what is already
    /// deleted stays counted.
    member this.CleanTargets(targets: CleanTarget list, ?ct: CancellationToken) =
        let ct = defaultArg ct CancellationToken.None
        stats <- { BytesFreed = 0uL; FilesDeleted = 0; FoldersDeleted = 0; Errors = 0; Warnings = 0 }
        // Groups whose app was open: a group has one target per path, but is reported once.
        let skippedOpen = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        // Taken anew for each group, so an app opened during a long cleanup is still noticed.
        let mutable running = ("", HashSet<string>())
        let isOpen (target: CleanTarget) close =
            if fst running <> target.Name then running <- (target.Name, CleanTargets.runningProcesses())
            CleanTargets.isOpen (snd running) close

        for target in targets |> Seq.takeWhile (fun _ -> not ct.IsCancellationRequested) do
            let path = Environment.ExpandEnvironmentVariables(target.Path)
            let openApp =
                target.CloseFirst
                |> Option.filter (fun close -> skippedOpen.Contains(target.Name) || isOpen target close)
            if isExcluded path then
                Log.Warning("SKIP (PROTECTED): {Name}", target.Name)
                onFileProcessed.Trigger(sprintf "SKIP (PROTECTED): %s" target.Name)
            elif openApp.IsSome then
                if skippedOpen.Add(target.Name) then
                    let app = openApp.Value.App
                    Log.Warning("SKIP (OPEN): {Name:l}, because {App:l} is open. Close it and clean again.", target.Name, app)
                    onFileProcessed.Trigger(sprintf "SKIP (OPEN): %s, because %s is open" target.Name app)
                    stats <- { stats with Warnings = stats.Warnings + 1 }
            else
                for resolvedPath in expandWildcardPath path do
                    let before = stats
                    if Directory.Exists(resolvedPath) then
                        Log.Information("[{Source}] PURGING: {Name}", target.SourceFile, target.Name)
                        onFileProcessed.Trigger(sprintf "[%s] PURGING: %s" target.SourceFile target.Name)
                        this.CleanDirectory(resolvedPath, target.IsRecursive, ct)
                        // A rule path that is a junction stays: it is how the cache was moved
                        // to another drive, and the tool would recreate the folder on this one.
                        if target.DeleteFolder && not ct.IsCancellationRequested && not (isLink resolvedPath) then
                            try
                                Directory.Delete(resolvedPath, false)
                                stats <- { stats with FoldersDeleted = stats.FoldersDeleted + 1 }
                            with _ -> ()
                        this.LogPurgeSummary(target, before)
                    elif File.Exists(resolvedPath) && not (CleanTargets.isProtectedEventLog (Path.GetFileName resolvedPath)) then
                        Log.Information("[{Source}] PURGING: {Name}", target.SourceFile, target.Name)
                        onFileProcessed.Trigger(sprintf "[%s] PURGING: %s" target.SourceFile target.Name)
                        this.CleanFile(resolvedPath, FileInfo(resolvedPath).Length)
                        this.LogPurgeSummary(target, before)

    // Per-file lines are Debug-only (file log); the terminal gets one summary per rule path.
    member private this.LogPurgeSummary(target: CleanTarget, before: CleanStats) =
        Log.Information(
            "[{Source}] PURGED: {Name} ({Files} files, {Size}, {Locked} locked)",
            target.SourceFile,
            target.Name,
            stats.FilesDeleted - before.FilesDeleted,
            ByteSizeLib.ByteSize.FromBytes(float (stats.BytesFreed - before.BytesFreed)).ToString(),
            stats.Warnings - before.Warnings)

    member private this.CleanDirectory(dirPath: string, recursive: bool, ct: CancellationToken) =
        let contents = walk dirPath recursive ct
        stats <- { stats with Errors = stats.Errors + contents.Unreadable }
        for struct (file, length) in contents.Files do
            if not ct.IsCancellationRequested then this.CleanFile(file, length)
        if recursive && not ct.IsCancellationRequested then
            for dir in Seq.rev contents.Folders do
                try
                    Directory.Delete(dir)
                    stats <- { stats with FoldersDeleted = stats.FoldersDeleted + 1 }
                with ex -> Log.Debug("SKIP (FOLDER): {Path}: {Reason}", dir, ex.Message)

    member private this.CleanFile(filePath: string, length: int64) =
        try
            Log.Debug("DELETE: {Path}", filePath)
            onFileProcessed.Trigger("PURGING: " + filePath)
            File.Delete(filePath)
            stats <- { stats with
                        BytesFreed = stats.BytesFreed + uint64 length
                        FilesDeleted = stats.FilesDeleted + 1 }
        with ex ->
            Log.Debug("SKIP (LOCKED): {Path}: {Reason}", filePath, ex.Message)
            onFileProcessed.Trigger("SKIP (LOCKED): " + Path.GetFileName(filePath))
            stats <- { stats with Warnings = stats.Warnings + 1 }

    member this.GetStats() = stats

    member this.SaveStatsToDatabase() =
        let history = CleaningHistory.GetInstance()
        let session = {
            Timestamp = DateTime.Now
            BytesFreed = stats.BytesFreed
            FilesDeleted = stats.FilesDeleted
            FoldersDeleted = stats.FoldersDeleted
            Errors = stats.Errors
            Warnings = stats.Warnings
        }
        history.SaveSession(session)
