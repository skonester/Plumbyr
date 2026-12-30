namespace WindowsCleaner

open System
open System.IO
open System.Diagnostics
open System.Runtime.InteropServices
open System.Text
open System.Threading

// Driver mutations remain here; read-only inventory/update scans use DriverScanner.
module DriverService =

    let private cachePath () = Path.Combine(AppFiles.dataDirectory(), "drivers-last-scan.json")
    let private runScan mode ct = DriverScanner.worker (AppFiles.get "Drivers/DriverScan.ps1") mode ct
    let scanDrivers ct = DriverScanner.scanInventoryWith runScan ct
    let checkDriverUpdates ct = DriverScanner.scanUpdatesWith runScan (cachePath()) ct
    let lastDriverScan () = DriverScanner.loadLastScan (cachePath())
    let scanner = { Inventory = scanDrivers; Updates = checkDriverUpdates; LastScan = lastDriverScan }

    [<DllImport("kernel32.dll")>]
    extern uint32 private GetOEMCP()

    // DISM, pnputil and Windows PowerShell write redirected output in the OEM code page.
    let private toolEncoding = lazy (
        match CodePagesEncodingProvider.Instance.GetEncoding(int (GetOEMCP())) with
        | null -> Encoding.UTF8
        | encoding -> encoding)

    let private systemTool (relative: string) = Path.Combine(Environment.SystemDirectory, relative)

    /// Runs a Windows tool to its end. Cancelling <paramref name="ct"/> kills it, so pass a real
    /// token only for work that is safe to abandon, never for a driver installation.
    let runProcess (exe: string) (args: string list) (ct: CancellationToken) (onLog: string -> unit) =
        ct.ThrowIfCancellationRequested()
        try
            let psi = ProcessStartInfo(exe)
            for arg in args do psi.ArgumentList.Add(arg)
            psi.UseShellExecute        <- false
            psi.CreateNoWindow         <- true
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError  <- true
            psi.StandardOutputEncoding <- toolEncoding.Value
            psi.StandardErrorEncoding  <- toolEncoding.Value
            use proc = Process.Start(psi)
            if isNull proc then failwith "Windows did not start it."
            proc.OutputDataReceived.Add(fun e -> if not (isNull e.Data) then onLog e.Data)
            proc.ErrorDataReceived.Add(fun e ->  if not (isNull e.Data) then onLog (sprintf "ERR: %s" e.Data))
            proc.BeginOutputReadLine()
            proc.BeginErrorReadLine()
            use _ = ct.Register(fun () ->
                try proc.Kill(entireProcessTree = true)
                with ex -> onLog (sprintf "[WARNING] Could not stop '%s': %s" exe ex.Message))
            proc.WaitForExit()
            ct.ThrowIfCancellationRequested()
            proc.ExitCode
        with
        | :? OperationCanceledException -> reraise()
        | ex ->
            onLog (sprintf "[ERROR] Failed to run '%s': %s" exe ex.Message)
            -1

    /// A picked folder without its trailing separator, except on a drive root: "D:" alone means
    /// the current folder on D:, so a root stays "D:\".
    let cleanFolderPath (path: string) =
        let trimmed = path.Trim()
        let rooted = if trimmed.Length = 2 && trimmed.[1] = ':' then trimmed + "\\" else trimmed
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(rooted))

    // ------------------------------------------------------------------
    // 2) Export driver list to CSV
    // ------------------------------------------------------------------

    /// A quoted CSV value. One that a spreadsheet would run as a formula gets a leading apostrophe.
    let csvField (value: string) =
        let text = if isNull value then "" else value
        let safe = if text <> "" && "=+-@\t\r".Contains(text.[0]) then "'" + text else text
        "\"" + safe.Replace("\"", "\"\"") + "\""

    let exportDriversCsv (drivers: DriverItem list) (filePath: string) =
        use sw = new StreamWriter(filePath, false, Encoding.UTF8)
        sw.WriteLine("DeviceName,DeviceClass,Manufacturer,DriverVersion,DriverDate,InfName")
        for d in drivers do
            sw.WriteLine(sprintf "%s,%s,%s,%s,%s,%s"
                (csvField d.DeviceName) (csvField d.DeviceClass) (csvField d.Manufacturer)
                (csvField d.DriverVersion) (csvField d.DriverDate) (csvField d.InfName))

    // StellarHub's selected-update flow, with exact revisions and confirmed outcomes.
    let installSelectedDriverUpdates updates restorePoint ct onEvent =
        DriverInstaller.validateSelection updates
        // Installation may change the machine even if its worker later fails.
        // Never retain a pre-install scan as the next launch's available updates.
        let cache = cachePath()
        if File.Exists cache then File.Delete cache
        DriverInstaller.run (AppFiles.get "Drivers/DriverInstall.ps1") (AppFiles.dataDirectory()) updates restorePoint ct onEvent

    let installer: DriverInstallBackend = installSelectedDriverUpdates

    // ------------------------------------------------------------------
    // 5) Backup 3rd-party drivers via DISM
    //    (mirrors DriveUpdateV3.ps1 BackupDrivers task)
    // ------------------------------------------------------------------

    let backupDrivers (destPath: string) (ct: CancellationToken) (onLog: string -> unit) (onProgress: int -> unit) =
        try
            let cleanDest = cleanFolderPath destPath
            onLog (sprintf "Backing up drivers to: %s" cleanDest)
            if not (Directory.Exists(cleanDest)) then
                Directory.CreateDirectory(cleanDest) |> ignore
            onLog "Exporting drivers with DISM (this may take several minutes)..."
            onProgress 10
            let rc = runProcess (systemTool "dism.exe") [ "/online"; "/export-driver"; "/destination:" + cleanDest ] ct onLog
            onProgress 90
            if rc = 0 then
                let count = Directory.GetDirectories(cleanDest, "*", SearchOption.TopDirectoryOnly).Length
                onLog (sprintf "Backup complete: approximately %d driver package(s) exported." count)
            else
                onLog "[WARNING] DISM finished with a non-zero exit code. Check log above."
            onProgress 100
        with
        | :? OperationCanceledException ->
            onLog "Backup stopped. The destination may hold an incomplete set of drivers."
            reraise()
        | ex ->
            onLog (sprintf "[ERROR] Backup failed: %s" ex.Message)

    // ------------------------------------------------------------------
    // 6) Install drivers from a folder (recursive .inf scan + pnputil)
    //    (mirrors DriveUpdateV3.ps1 InstallDrivers task)
    // ------------------------------------------------------------------

    let installDriversFromFolder (folderPath: string) (ct: CancellationToken) (onLog: string -> unit) (onProgress: int -> unit) =
        let cleanFolder = cleanFolderPath folderPath
        onLog (sprintf "Installing drivers from: %s" cleanFolder)
        if not (Directory.Exists(cleanFolder)) then
            onLog (sprintf "[ERROR] Folder not found: %s" folderPath)
        else
            try
                let infFiles = Directory.GetFiles(cleanFolder, "*.inf", SearchOption.AllDirectories)
                if infFiles.Length = 0 then
                    onLog "[ERROR] No .inf driver files found in the selected folder."
                else
                    onLog (sprintf "Found %d .inf file(s). Installing..." infFiles.Length)
                    let mutable ok   = 0
                    let mutable fail = 0
                    for i in 0 .. infFiles.Length - 1 do
                        // Stopping waits for the current driver: killing pnputil could leave it half installed.
                        if not ct.IsCancellationRequested then
                            let inf = infFiles.[i]
                            onLog (sprintf "[%d/%d] %s" (i+1) infFiles.Length (Path.GetFileName(inf)))
                            let rc = runProcess (systemTool "pnputil.exe") [ "/add-driver"; inf; "/install" ] CancellationToken.None onLog
                            if rc = 0 then ok <- ok + 1 else fail <- fail + 1
                            onProgress (10 + int (float (i+1) / float infFiles.Length * 85.0))
                    onProgress 100
                    onLog ""
                    let skipped = infFiles.Length - ok - fail
                    if skipped > 0 then onLog (sprintf "Installation stopped: %d succeeded, %d failed, %d not attempted." ok fail skipped)
                    else onLog (sprintf "Installation complete: %d succeeded, %d failed." ok fail)
                    if ok > 0 then onLog "Note: A reboot may be required for some drivers to take effect."
            with ex ->
                onLog (sprintf "[ERROR] Install failed: %s" ex.Message)

    // ------------------------------------------------------------------
    // 7) Create a System Restore Point via PowerShell
    //    (mirrors DriveUpdateV3.ps1 New-RestorePoint function)
    // ------------------------------------------------------------------

    let createRestorePoint (description: string) (onLog: string -> unit) =
        onLog (sprintf "Creating system restore point: '%s'..." description)
        try
            let sysDrive = Path.GetPathRoot(Environment.SystemDirectory).Replace("'", "''")
            let escaped  = description.Replace("'", "''")
            let script   = sprintf "Enable-ComputerRestore -Drive '%s' -ErrorAction SilentlyContinue; Checkpoint-Computer -Description '%s' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop" sysDrive escaped
            let rc = runProcess (systemTool "WindowsPowerShell/v1.0/powershell.exe") [ "-NoProfile"; "-NonInteractive"; "-Command"; script ] CancellationToken.None onLog
            if rc = 0 then
                onLog "System restore point created successfully!"
                true
            else
                onLog "[ERROR] Failed to create restore point. Try running as administrator."
                false
        with ex ->
            onLog (sprintf "[ERROR] %s" ex.Message)
            false
