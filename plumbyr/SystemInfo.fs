namespace WindowsCleaner

open System
open System.IO
open System.Management
open Microsoft.Win32
open System.Runtime.InteropServices
open Vortice.DXGI

type SystemInfoData = {
    OS: string
    Processor: string
    Memory: string
    GPU: string
    Architecture: string
}

type DiagnosticItem = {
    Section: string
    Name: string
    Value: string
}

type GpuAdapterInfo = {
    Name: string
    DedicatedVideoMemoryBytes: uint64
    DedicatedSystemMemoryBytes: uint64
    SharedSystemMemoryBytes: uint64
    DriverVersion: string option
    IsSoftware: bool
}

module SystemInfo =
    let private unknown = "Unknown"

    [<Struct; StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)>]
    type private MemoryStatusEx =
        val mutable dwLength: uint32
        val mutable dwMemoryLoad: uint32
        val mutable ullTotalPhys: uint64
        val mutable ullAvailPhys: uint64
        val mutable ullTotalPageFile: uint64
        val mutable ullAvailPageFile: uint64
        val mutable ullTotalVirtual: uint64
        val mutable ullAvailVirtual: uint64
        val mutable ullAvailExtendedVirtual: uint64

    [<DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)>]
    extern bool private GlobalMemoryStatusEx(MemoryStatusEx& lpBuffer)

    let private stringValue (mo: ManagementBaseObject) propertyName =
        try
            match mo.Properties.[propertyName].Value with
            | null -> None
            | value ->
                let text = string value
                if String.IsNullOrWhiteSpace text then None else Some text
        with _ -> None

    let private uint64Value (mo: ManagementBaseObject) propertyName =
        try
            match mo.Properties.[propertyName].Value with
            | null -> None
            | :? uint64 as value -> Some value
            | :? uint32 as value -> Some(uint64 value)
            | :? int64 as value when value >= 0L -> Some(uint64 value)
            | :? int as value when value >= 0 -> Some(uint64 value)
            | value ->
                match UInt64.TryParse(string value) with
                | true, parsed -> Some parsed
                | _ -> None
        with _ -> None

    /// Reads each row of a WMI class with `read`, which must not keep the row.
    let private query className (properties: string list) (read: ManagementBaseObject -> 'T option) =
        try
            let text = sprintf "SELECT %s FROM %s" (String.concat ", " properties) className
            use searcher = new ManagementObjectSearcher(text)
            use rows = searcher.Get()
            [ for row in rows do
                use row = row
                yield! Option.toList (read row) ]
        with _ -> []

    /// In 1024-based units, as Windows shows memory and drive sizes.
    let formatBytes (bytes: uint64) =
        let gb = float bytes / 1073741824.0
        if gb >= 1024.0 then sprintf "%.2f TB" (gb / 1024.0)
        else sprintf "%.2f GB" gb

    let private formatGpuMemory bytes =
        if bytes = 0UL then unknown
        else
            let gib = float bytes / 1073741824.0
            let cardClass = int (Math.Round(gib, MidpointRounding.AwayFromZero))
            if cardClass > 0 && abs (gib - float cardClass) < 0.25 then
                sprintf "%.2f GiB (~%d GB)" gib cardClass
            else
                sprintf "%.2f GiB" gib

    let private add section name value =
        { Section = section; Name = name; Value = if String.IsNullOrWhiteSpace value then unknown else value }

    let private getRegistryValue (hive: RegistryKey) (subKey: string) (name: string) =
        try
            use key = hive.OpenSubKey(subKey)
            if isNull key then None
            else
                match key.GetValue(name) with
                | null -> None
                | value ->
                    let text = string value
                    if String.IsNullOrWhiteSpace text then None else Some text
        with _ -> None

    let private getMemoryStatus () =
        try
            let mutable status = MemoryStatusEx()
            status.dwLength <- uint32 (Marshal.SizeOf<MemoryStatusEx>())
            if GlobalMemoryStatusEx(&status) then Some status else None
        with _ -> None

    let private fixedDisksFromDriveInfo () =
        try
            DriveInfo.GetDrives()
            |> Array.filter (fun drive -> drive.DriveType = DriveType.Fixed && drive.IsReady)
            |> Array.toList
        with _ -> []

    /// Bytes of physical memory in use, and installed.
    let getMemoryUse () =
        getMemoryStatus() |> Option.map (fun status -> status.ullTotalPhys - status.ullAvailPhys, status.ullTotalPhys)

    /// Name, bytes used and size of each fixed drive.
    let getDriveUse () =
        fixedDisksFromDriveInfo()
        |> List.choose (fun drive ->
            try Some(drive.Name.TrimEnd('\\'), uint64 (drive.TotalSize - drive.TotalFreeSpace), uint64 drive.TotalSize)
            with _ -> None)

    let private getWmiGpuDriverVersions () =
        let videoDrivers =
            query "Win32_VideoController" [ "Name"; "DriverVersion" ] (fun gpu ->
                match stringValue gpu "Name" with
                | Some name ->
                    Some(name, stringValue gpu "DriverVersion")
                | None -> None)

        let signedDrivers =
            query "Win32_PnPSignedDriver" [ "DeviceName"; "DriverVersion"; "DeviceClass" ] (fun driver ->
                let deviceClass = stringValue driver "DeviceClass" |> Option.defaultValue ""
                if not (deviceClass.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase)) then None
                else
                    match stringValue driver "DeviceName" with
                    | Some name -> Some(name, stringValue driver "DriverVersion")
                    | None -> None)

        videoDrivers @ signedDrivers
        |> List.distinctBy fst

    let private getWmiGpuNames () =
        query "Win32_VideoController" [ "Name" ] (fun gpu -> stringValue gpu "Name")

    let private lookupDriverVersion versions (gpuName: string) =
        versions
        |> List.tryPick (fun (name: string, version) ->
            if name.Equals(gpuName, StringComparison.OrdinalIgnoreCase) then version
            elif gpuName.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(gpuName, StringComparison.OrdinalIgnoreCase) then version
            else None)

    /// Driver versions come from Win32_PnPSignedDriver, one of the slowest WMI classes.
    let private getDxgiAdapters includeDriverVersions =
        try
            let versions = if includeDriverVersions then getWmiGpuDriverVersions() else []
            use factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>()
            let adapters = ResizeArray<GpuAdapterInfo>()
            let mutable index = 0u
            let mutable keepGoing = true

            while keepGoing do
                let mutable adapter: IDXGIAdapter1 = null
                let result = factory.EnumAdapters1(index, &adapter)
                if result.Success && not (isNull adapter) then
                    try
                        let desc = adapter.Description1
                        let dedicatedVideoMemory = uint64 desc.DedicatedVideoMemory
                        let dedicatedSystemMemory = uint64 desc.DedicatedSystemMemory
                        let sharedSystemMemory = uint64 desc.SharedSystemMemory
                        let isSoftware = desc.Flags.HasFlag(AdapterFlags.Software)

                        adapters.Add({
                            Name = if String.IsNullOrWhiteSpace desc.Description then unknown else desc.Description
                            DedicatedVideoMemoryBytes = dedicatedVideoMemory
                            DedicatedSystemMemoryBytes = dedicatedSystemMemory
                            SharedSystemMemoryBytes = sharedSystemMemory
                            DriverVersion = lookupDriverVersion versions desc.Description
                            IsSoftware = isSoftware
                        })
                    finally
                        adapter.Dispose()
                    index <- index + 1u
                else
                    keepGoing <- false

            adapters |> Seq.toList
        with _ -> []

    let getOsInfo () =
        let value = getRegistryValue Registry.LocalMachine @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"
        match value "ProductName" with
        | None -> RuntimeInformation.OSDescription
        | Some product ->
            // Windows 11 still calls itself Windows 10 in this value.
            let name =
                if Environment.OSVersion.Version.Build >= 22000 then product.Replace("Windows 10", "Windows 11")
                else product
            let build =
                let number = string Environment.OSVersion.Version.Build
                match value "UBR" with
                | Some revision -> sprintf "(Build %s.%s)" number revision
                | None -> sprintf "(Build %s)" number
            [ Some name; value "DisplayVersion"; Some build ] |> List.choose id |> String.concat " "

    let getCpuInfo () =
        getRegistryValue Registry.LocalMachine @"HARDWARE\DESCRIPTION\System\CentralProcessor\0" "ProcessorNameString"
        |> Option.orElse (Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") |> Option.ofObj)
        |> Option.map (fun name -> name.Trim())
        |> Option.defaultValue unknown

    let getRamInfo () =
        getMemoryStatus()
        |> Option.map (fun status -> formatBytes status.ullTotalPhys)
        |> Option.defaultValue unknown

    let getGpuInfo () =
        let dxgiGpus =
            getDxgiAdapters false
            |> List.filter (fun gpu -> not gpu.IsSoftware)
            |> List.map (fun gpu -> gpu.Name)
            |> List.distinct

        let gpus =
            if not (List.isEmpty dxgiGpus) then dxgiGpus
            else
                getWmiGpuNames() |> List.distinct

        match gpus with
        | [] -> unknown
        | [ gpu ] -> gpu
        | many -> String.Join(", ", many)

    /// What the Dashboard shows. Uses the registry, the memory API and DXGI, and asks WMI only
    /// when DXGI finds no graphics card.
    let getSummary () =
        {
            OS = getOsInfo()
            Processor = getCpuInfo()
            Memory = getRamInfo()
            GPU = getGpuInfo()
            Architecture = RuntimeInformation.OSArchitecture.ToString()
        }

    let getDiagnostics () =
        let info = getSummary()

        let osItems = [
            add "Operating System" "OS" info.OS
            add "Operating System" "Architecture" info.Architecture
            add "Operating System" ".NET Runtime" RuntimeInformation.FrameworkDescription
        ]

        let hardwareItems = [
            add "Hardware" "CPU" info.Processor
            add "Hardware" "Memory" info.Memory
            add "Hardware" "GPU" info.GPU
        ]

        let wmiDiskItems =
            query "Win32_LogicalDisk" [ "DeviceID"; "VolumeName"; "DriveType"; "FreeSpace"; "Size"; "FileSystem" ] (fun disk ->
                let driveType = uint64Value disk "DriveType" |> Option.defaultValue 0UL
                if driveType <> 3UL then None
                else
                    let id = stringValue disk "DeviceID" |> Option.defaultValue "Disk"
                    let name = stringValue disk "VolumeName" |> Option.defaultValue ""
                    let fileSystem = stringValue disk "FileSystem" |> Option.defaultValue unknown
                    let label = if String.IsNullOrWhiteSpace name then id else sprintf "%s (%s)" id name
                    match uint64Value disk "FreeSpace", uint64Value disk "Size" with
                    | Some freeBytes, Some sizeBytes ->
                        Some(add "Storage" label (sprintf "%s free / %s total, %s" (formatBytes freeBytes) (formatBytes sizeBytes) fileSystem))
                    | _ -> Some(add "Storage" label fileSystem))

        let diskItems =
            if not (List.isEmpty wmiDiskItems) then wmiDiskItems
            else
                fixedDisksFromDriveInfo()
                |> List.map (fun drive ->
                    add "Storage" drive.Name (sprintf "%s free / %s total, %s" (formatBytes (uint64 drive.AvailableFreeSpace)) (formatBytes (uint64 drive.TotalSize)) drive.DriveFormat))

        let videoItems =
            let dxgiItems =
                getDxgiAdapters true
                |> List.filter (fun gpu -> not gpu.IsSoftware)
                |> List.map (fun gpu ->
                    let dedicated = formatGpuMemory gpu.DedicatedVideoMemoryBytes
                    let shared = formatGpuMemory gpu.SharedSystemMemoryBytes
                    let driver = gpu.DriverVersion |> Option.defaultValue unknown
                    add "Display" gpu.Name (sprintf "Dedicated VRAM: %s, Shared memory: %s, Driver: %s" dedicated shared driver))

            if not (List.isEmpty dxgiItems) then dxgiItems
            else
                query "Win32_VideoController" [ "Name"; "AdapterRAM"; "DriverVersion" ] (fun gpu ->
                    let ram = uint64Value gpu "AdapterRAM" |> Option.map formatBytes |> Option.defaultValue unknown
                    let driver = stringValue gpu "DriverVersion" |> Option.defaultValue unknown
                    Some(stringValue gpu "Name", sprintf "VRAM: %s, Driver: %s" ram driver))
                |> List.mapi (fun index (name, value) ->
                    add "Display" (name |> Option.defaultValue (sprintf "GPU %d" (index + 1))) value)

        [ osItems; hardwareItems; diskItems; videoItems ]
        |> List.concat

    let formatDiagnosticsReport () =
        let lines = ResizeArray<string>()
        lines.Add("PLUMBYR SYSTEM DIAGNOSTICS")
        lines.Add(sprintf "Generated: %s" (DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")))
        lines.Add("")

        getDiagnostics()
        |> List.groupBy (fun item -> item.Section)
        |> List.iter (fun (section, items) ->
            lines.Add(section.ToUpperInvariant())
            for item in items do
                let normalizedName = item.Name.TrimEnd('\\')
                let label =
                    if normalizedName.EndsWith(":", StringComparison.Ordinal) then normalizedName
                    else normalizedName + ":"
                lines.Add(sprintf "  %-18s %s" label item.Value)
            lines.Add(""))

        lines |> Seq.toList
