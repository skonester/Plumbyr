namespace WindowsCleaner

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Security.Cryptography
open System.Threading

/// Embedded payloads are unpacked per build, on first use; writable user data stays separate.
module AppFiles =
    let private assembly = typeof<CleanTarget>.Assembly
    let private prefix = "Plumbyr.Payload/"
    let private dataRoot = lazy (
        let root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Plumbyr")
        Directory.CreateDirectory(root) |> ignore
        root)
    let dataDirectory () = dataRoot.Value

    let private lockName = "in-use.lock"
    let private runtimeRoot () = Path.Combine(dataDirectory(), "runtime")
    let private buildId = assembly.ManifestModule.ModuleVersionId.ToString("N")

    /// Opens a build's folder for use. While the returned handle is open, `pruneRuntimes` in
    /// another Plumbyr leaves the folder alone.
    let holdRuntime (folder: string) : IDisposable =
        let rec hold attempt =
            let opened =
                try
                    Directory.CreateDirectory(folder) |> ignore
                    Some (new FileStream(Path.Combine(folder, lockName), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read))
                // Another Plumbyr may be removing this folder right now.
                with :? IOException | :? UnauthorizedAccessException when attempt < 100 -> None
            match opened with
            | Some handle -> handle :> IDisposable
            | None ->
                Thread.Sleep(50)
                hold (attempt + 1)
        hold 0

    // Held until the process exits.
    let mutable private runtimeLock: IDisposable = null
    let private payloadRoot = lazy (
        let root = Path.Combine(runtimeRoot(), buildId)
        runtimeLock <- holdRuntime root
        root)

    let private extract (owner: Assembly, name: string) =
        let relative = name.Substring(prefix.Length)
        let target = Path.GetFullPath(Path.Combine(payloadRoot.Value, relative.Replace('/', Path.DirectorySeparatorChar)))
        if not (target.StartsWith(payloadRoot.Value + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) then
            failwith "Invalid bundled resource path."
        use source = owner.GetManifestResourceStream(name)
        if isNull source then failwithf "Bundled file is missing: %s" relative
        // Plumbyr runs these files as administrator from a folder any program of this user can
        // write to, so compare contents. A size, date or saved hash there could be forged.
        let matches () =
            if not (File.Exists(target)) then false
            else
                use existing = File.OpenRead(target)
                existing.Length = source.Length && SHA256.HashData(existing) = SHA256.HashData(source)
        if not (matches()) then
            Directory.CreateDirectory(Path.GetDirectoryName(target)) |> ignore
            source.Position <- 0L
            let temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp"
            try
                use output = File.Create(temporary)
                source.CopyTo(output)
                output.Dispose()
                File.Move(temporary, target, true)
            finally
                try File.Delete(temporary) with _ -> ()
        target

    let private groupOf (relative: string) = relative.Split('/')[0]

    let private payloadNames (owner: Assembly) =
        owner.GetManifestResourceNames() |> Array.filter (fun name -> name.StartsWith(prefix, StringComparison.Ordinal))

    /// One top-level payload folder, such as "Kudu". Its files are used together (the browser
    /// worker imports its vendor files), so they are unpacked together, on first use.
    type private Group(name: string, names: string array) =
        let mutable files: Map<string, string> option = None
        member this.Files =
            lock this (fun () ->
                match files with
                | Some ready -> ready
                | None ->
                    // Node is in an assembly of its own (plumbyr/NodeRuntime), so that starting
                    // Plumbyr doesn't decompress it.
                    let node =
                        if name <> "Kudu" then [||]
                        else
                            let owner = Assembly.Load "Plumbyr.Node"
                            payloadNames owner |> Array.map (fun name -> owner, name)
                    // A failure isn't kept, so the next use tries again.
                    let ready =
                        Array.append (names |> Array.map (fun name -> assembly, name)) node
                        |> Array.map (fun (owner, name) -> name.Substring(prefix.Length), extract (owner, name))
                        |> Map.ofArray
                    files <- Some ready
                    ready)


    let private groups = lazy (
        payloadNames assembly
        |> Array.groupBy (fun name -> groupOf (name.Substring(prefix.Length)))
        |> Array.map (fun (group, names) -> group, Group(group, names))
        |> Map.ofArray)

    /// The path of a bundled file. The first call for a group unpacks and verifies it, which
    /// reads about 190 MB for "Kudu" (it holds Node), so call that one off the UI thread.
    let get (relative: string) =
        let relative = relative.Replace('\\', '/')
        let path =
            groups.Value
            |> Map.tryFind (groupOf relative)
            |> Option.bind (fun group -> group.Files |> Map.tryFind relative)
        match path with
        | Some path -> path
        | None -> failwithf "Bundled file is missing: %s" relative

    /// Reads a bundled file without unpacking it.
    let openRead (relative: string) : Stream =
        match assembly.GetManifestResourceStream(prefix + relative) with
        | null -> failwithf "Bundled file is missing: %s" relative
        | stream -> stream

    let rulesDirectory () =
        get "win32rules/system.json" |> Path.GetDirectoryName

    /// Removes the folders other builds unpacked under `root`, and returns how many were removed
    /// and how many could not be. Folders in use are kept. Builds up to 1.0.6 don't mark theirs,
    /// so unmarked folders are kept while `otherRunning` says another Plumbyr is open.
    let pruneRuntimes (root: string) (current: string) (otherRunning: bool) =
        let mutable removed, failed = 0, 0
        let folders =
            let info = DirectoryInfo(root)
            if info.Exists && not (info.Attributes.HasFlag FileAttributes.ReparsePoint) then info.GetDirectories() else [||]
        for folder in folders do
            let isBuild = fst (Guid.TryParseExact(folder.Name, "N"))
            let isCurrent = folder.Name.Equals(current, StringComparison.OrdinalIgnoreCase)
            let marker = Path.Combine(folder.FullName, lockName)
            if isBuild && not isCurrent && not (folder.Attributes.HasFlag FileAttributes.ReparsePoint)
               && (File.Exists marker || not otherRunning) then
                try
                    // Fails while the owner holds it, and keeps a new owner waiting until we finish.
                    use hold = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)
                    for child in folder.GetDirectories() do child.Delete(true)
                    for file in folder.GetFiles() do
                        if file.Name <> lockName then file.Delete()
                    hold.Dispose()
                    folder.Delete(false)
                    removed <- removed + 1
                with :? IOException | :? UnauthorizedAccessException -> failed <- failed + 1
        removed, failed

    let pruneOldRuntimes () =
        let otherRunning =
            let running = Process.GetProcessesByName("Plumbyr")
            try running |> Array.exists (fun p -> p.Id <> Environment.ProcessId)
            finally for p in running do p.Dispose()
        pruneRuntimes (runtimeRoot()) buildId otherRunning
