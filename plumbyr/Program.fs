namespace WindowsCleaner

open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Data
open Avalonia.Media
open Avalonia.Media.Imaging
open Avalonia.Layout
open Avalonia.Threading
open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Diagnostics
open System.Collections.Generic
open Avalonia.Platform.Storage
open AvaloniaEdit
open AvaloniaEdit.Editing
open Serilog
open Serilog.Core
open Serilog.Events
open ByteSizeLib
open Synthora
open Synthora.Controls
open Synthora.Overlays

type TerminalSink(onLog: string -> unit) =
    interface ILogEventSink with
        member this.Emit(le) = onLog (le.RenderMessage())

module AppLogging =
    let private logPath () =
        Path.Combine(AppFiles.dataDirectory(), "plumbyr_log.txt")

    let mutable private uiLog : (string -> unit) option = None

    /// Shows log messages in the activity log from now on. The logger itself is configured once,
    /// before there is a window: a second one would leave the first one's log file open.
    let attachUi (writer: string -> unit) = uiLog <- Some writer

    let show (line: string) = uiLog |> Option.iter (fun write -> write line)

    let configure () =
        Log.Logger <-
            LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.File(
                    logPath(),
                    rollingInterval = RollingInterval.Day,
                    retainedFileCountLimit = Nullable<int>(14),
                    outputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .WriteTo.Debug(outputTemplate = "[{Level:u3}] {Message:lj}{NewLine}{Exception}")
                // Debug carries per-file noise (thousands of lines per purge) - file log only.
                .WriteTo.Sink(TerminalSink(show),
                              restrictedToMinimumLevel = LogEventLevel.Information)
                .CreateLogger()

/// Errors nobody caught. Each is written to the log file and shown in the activity log.
module ErrorLogging =
    /// Work started and not waited for reports its error only here, once the garbage collector
    /// finds it. Plumbyr keeps running.
    let watchTasks () =
        TaskScheduler.UnobservedTaskException.Add(fun args ->
            Log.Error(args.Exception.Flatten(), "A background task failed")
            args.SetObserved())

    /// An error in the window's own code still closes Plumbyr, as before; this records it first.
    /// Call it once Avalonia has started: touching the dispatcher earlier would create a wrong one.
    let watchWindow () =
        Dispatcher.UIThread.UnhandledException.Add(fun args -> Log.Fatal(args.Exception, "Unhandled error in the window"))

// Identifies which section of the app a TreeMenu nav entry switches to.
type NavKey =
    | NavDashboard
    | NavTerminal
    | NavCleaner of CleanCategory
    | NavBrowsers
    | NavSpaceMap
    | NavRecoverySources
    | NavRecoveredFiles
    | NavWindowsLeftovers
    | NavVirtualDisks
    | NavInstalledApps
    | NavStartup
    | NavDrivers
    | NavOptimize
    | NavSleep

/// One group on a cleaner page. Show updates its card after an analysis or a change to the selection.
type CleanerRow(target: CleanTarget, pathCount: int, key: string, selectedGroups: HashSet<string>, selectionChanged: unit -> unit) =
    inherit ObservableRow()
    let mutable results: ScanTargetResult list option = None

    member _.Key = key
    member _.Name = target.Name
    member _.Target = target
    member this.Selected
        with get () = selectedGroups.Contains key
        and set (value: bool) =
            if (if value then selectedGroups.Add key else selectedGroups.Remove key) then
                selectionChanged ()
    member _.Detail =
        let status =
            match results with
            | None -> "Not analyzed"
            | Some items when items |> List.exists (fun r -> r.Error.IsSome) -> "Found, but partly unreadable: the real size may be larger"
            | Some items when items |> List.exists (fun r -> r.Exists) -> "Found"
            | Some _ -> "Not found"
        sprintf "%s | %s | %d rule paths" (CleanTargets.getCategoryName target.Category) status pathCount
    member _.Size =
        match results with
        | Some items -> ByteSize.FromBytes(float (items |> List.sumBy (fun r -> r.EstimatedBytes))).ToString()
        | None -> "Analyze"
    member _.Files =
        match results with
        | Some items -> string (items |> List.sumBy (fun r -> r.FileCount))
        | None -> "-"
    member this.Show(latest: ScanTargetResult list option) =
        results <- latest
        this.Notify("Selected", "Detail", "Size", "Files")

module CleanerCard =
    let private bound (path: string) (block: TextBlock) =
        block.Bind(TextBlock.TextProperty, Binding(path)) |> ignore
        block

    let build (row: CleanerRow) =
        let target = row.Target
        let textLow = PageKit.brush "ThemeForegroundLowBrush"
        let titleRow = StackPanel(Orientation = Orientation.Horizontal, Spacing = 8.0)
        titleRow.Children.Add(TextBlock(Text = target.Name, FontWeight = FontWeight.Bold, FontSize = 14.0, VerticalAlignment = VerticalAlignment.Center))
        let tag text kind = titleRow.Children.Add(Tag(Content = text, TagType = kind, FontSize = 11.0, VerticalAlignment = VerticalAlignment.Center))
        if target.CheckFirst then tag "Check first" TagType.Warning
        target.CloseFirst |> Option.iter (fun close -> tag (sprintf "Skipped while %s is open" close.App) TagType.Information)

        let names = StackPanel(Spacing = 3.0, Margin = Thickness(10.0, 0.0, 0.0, 0.0))
        names.Children.Add(titleRow)
        names.Children.Add(TextBlock(FontSize = 11.0, Foreground = textLow, TextWrapping = TextWrapping.Wrap) |> bound "Detail")
        if not (String.IsNullOrEmpty target.Description) then
            names.Children.Add(TextBlock(Text = target.Description, FontSize = 10.0, Foreground = textLow, TextWrapping = TextWrapping.Wrap, MaxHeight = 34.0))
        let check = CheckBox(Content = names, VerticalAlignment = VerticalAlignment.Center)
        check.Bind(CheckBox.IsCheckedProperty, Binding("Selected", Mode = BindingMode.TwoWay)) |> ignore

        let size =
            TextBlock(Foreground = PageKit.brush "PrimaryBrush", FontWeight = FontWeight.Bold, FontSize = 13.0,
                      HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center) |> bound "Size"
        let files =
            TextBlock(Foreground = textLow, FontSize = 13.0,
                      HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center) |> bound "Files"
        let line = Grid(ColumnDefinitions = ColumnDefinitions("*,90,65"))
        Grid.SetColumn(size, 1)
        Grid.SetColumn(files, 2)
        line.Children.AddRange [check :> Control; size; files]
        Border(Background = PageKit.cardBackground (), CornerRadius = CornerRadius(8.0),
               Margin = Thickness(0.0, 0.0, 0.0, 14.0), Padding = Thickness(14.0, 10.0), Child = line) :> Control

    let template = lazy (Avalonia.Controls.Templates.FuncDataTemplate<CleanerRow>((fun row _ -> if isNull (box row) then null else build row), false))

type MainWindow() as this =
    inherit Window()

    let scanEngine = ScanEngine()
    let targetsList = ItemsControl()
    /// Every cleaner group opened so far, by its key, and the ones on screen.
    let cleanerRows = Dictionary<string, CleanerRow>()
    let mutable shownRows: CleanerRow list = []
    let selectedGroups = HashSet<string>()
    /// Categories whose default selection is made. It is made once, so unticking everything stays unticked.
    let preselected = HashSet<CleanCategory>()
    let mutable currentScanResults: ScanTargetResult list = []
    let totalFreedTxt = TextBlock(FontSize = 18.0, FontWeight = FontWeight.SemiBold)
    let totalFilesTxt = TextBlock(FontSize = 14.0)
    let foundItemsTxt = TextBlock(FontSize = 14.0)
    let selectionTxt = TextBlock(FontSize = 14.0)
    let actionStatusTxt = TextBlock(FontSize = 13.0, TextWrapping = TextWrapping.Wrap)

    let dashboardView = ContentControl()
    let terminalView = ContentControl()
    let cleanerView = ContentControl()

    // SVG Icons
    let DASH_SVG = "M10 20v-6h4v6h5v-8h3L12 3 2 12h3v8z"
    let TERM_SVG = "M20,19V7H4V19H20M20,5A2,2 0 0,1 22,7V19A2,2 0 0,1 20,21H4A2,2 0 0,1 2,19V7A2,2 0 0,1 4,5H20M13,17V15H18V17H13M9.58,13L5.57,9H8.4L11.7,12.3C12.09,12.69 12.09,13.32 11.7,13.71L8.4,17H5.57L9.58,13Z"
    let CLEAN_SVG = "M19.36 2.72L20.78 4.14L15.06 9.85C16.13 11.39 16.28 13.24 15.38 14.44L9.06 8.12C10.26 7.22 12.11 7.37 13.65 8.44L19.36 2.72M5.93 17.57C3.92 15.56 2.69 13.16 2.35 10.92L7.23 8.83L14.67 16.27L12.58 21.15C10.34 20.81 7.94 19.58 5.93 17.57Z"
    let HIST_SVG = "M13 3c-4.97 0-9 4.03-9 9H1l3.89 3.89.07.14L9 12H6c0-3.87 3.13-7 7-7s7 3.13 7 7-3.13 7-7 7c-1.93 0-3.68-.79-4.94-2.06l-1.42 1.42C8.27 19.99 10.51 21 13 21c4.97 0 9-4.03 9-9s-4.03-9-9-9zm-1 5v5l4.28 2.54.72-1.21-3.5-2.08V8H12z"
    let SYS_SVG = "M20 18c1.1 0 1.99-.9 1.99-2L22 6c0-1.1-.9-2-2-2H4c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2H0v2h24v-2h-4zM4 6h16v10H4V6z"
    let BROWSER_SVG = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm-1 17.93c-3.95-.49-7-3.85-7-7.93 0-.62.08-1.21.21-1.79L9 15v1c0 1.1.9 2 2 2v1.93zm6.9-2.54c-.26-.81-1-1.39-1.9-1.39h-1v-3c0-.55-.45-1-1-1H8v-2h2c.55 0 1-.45 1-1V7h2c1.1 0 2-.9 2-2v-.41c2.93 1.19 5 4.06 5 7.41 0 2.08-.8 3.97-2.1 5.39z"
    let APPS_SVG = "M4 8h4V4H4v4zm6 12h4v-4h-4v4zm-6 0h4v-4H4v4zm0-6h4v-4H4v4zm6 0h4v-4h-4v4zm6-10v4h4V4h-4zm-6 4h4V4h-4v4zm6 6h4v-4h-4v4zm0 6h4v-4h-4v4z"
    let SPACE_MAP_SVG = "M2 2h11v20H2V2zM15 2h7v8h-7V2zM15 12h7v10h-7V12z"
    let RECOVERED_FILES_SVG = "M14 2H6c-1.1 0-2 .9-2 2v16c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V8l-6-6zm0 2.8L17.2 8H14V4.8zM7 14l4-4v3h2a4 4 0 0 1 4 4v2h-2v-2a2 2 0 0 0-2-2h-2v3l-4-4z"
    let PRIVACY_SVG = "M18 8h-1V6c0-2.76-2.24-5-5-5S7 3.24 7 6v2H6c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V10c0-1.1-.9-2-2-2zm-6 9c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm3.1-9H8.9V6c0-1.71 1.39-3.1 3.1-3.1 1.71 0 3.1 1.39 3.1 3.1v2z"
    let GAME_SVG ="M21 6H3c-1.1 0-2 .9-2 2v8c0 1.1.9 2 2 2h18c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2zm-10 7H8v3H6v-3H3v-2h3V8h2v3h3v2zm4.5 2c-.83 0-1.5-.67-1.5-1.5s.67-1.5 1.5-1.5 1.5.67 1.5 1.5-.67 1.5-1.5 1.5zm4-3c-.83 0-1.5-.67-1.5-1.5S18.67 9 19.5 9s1.5.67 1.5 1.5-.67 1.5-1.5 1.5z"
    let DRIVER_SVG = "M22.7 19l-9.1-9.1c.9-2.3.4-5-1.5-6.9-2-2-5-2.4-7.4-1.3L9 6 6 9 1.6 4.7C.4 7.1.9 10.1 2.9 12.1c1.9 1.9 4.6 2.4 6.9 1.5l9.1 9.1c.4.4 1 .4 1.4 0l2.3-2.3c.5-.4.5-1.1.1-1.4z"
    let OPTIMIZE_SVG = "M3 17v2h6v-2H3zM3 5v2h10V5H3zm10 16v-2h8v-2h-8v-2h-2v6h2zM7 9v2H3v2h4v2h2V9H7zm14 4v-2H11v2h10zm-6-4h2V7h4V5h-4V3h-2v6z"
    let LEFTOVERS_SVG = "M21 10.12h-6.78l2.74-2.82c-2.73-2.7-7.15-2.8-9.88-.1-2.73 2.71-2.73 7.08 0 9.79s7.15 2.71 9.88 0C18.32 15.65 19 14.08 19 12.1h2c0 1.98-.88 4.55-2.64 6.29-3.51 3.48-9.21 3.48-12.72 0-3.5-3.47-3.53-9.11-.02-12.58s9.14-3.47 12.65 0L21 3v7.12z"
    let VIRTUAL_DISKS_SVG = "M2 20h20v-4H2v4zm2-3h2v2H4v-2zM2 4v4h20V4H2zm4 3H4V5h2v2zm-4 7h20v-4H2v4zm2-3h2v2H4v-2z"
    let INSTALLED_APPS_SVG = "M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z"
    let STARTUP_SVG = "M13 3h-2v10h2V3zm4.83 2.17l-1.42 1.42C17.99 7.86 19 9.81 19 12c0 3.87-3.13 7-7 7s-7-3.13-7-7c0-2.19 1.01-4.14 2.58-5.42L6.17 5.17C4.23 6.82 3 9.26 3 12c0 4.97 4.03 9 9 9s9-4.03 9-9c0-2.74-1.23-5.18-3.17-6.83z"
    let DEV_TOOLS_SVG = "M9.4 16.6L4.8 12l4.6-4.6L8 6l-6 6 6 6 1.4-1.4zm5.2 0l4.6-4.6-4.6-4.6L16 6l6 6-6 6-1.4-1.4z"

    let mutable currentCategory: CleanCategory option = None
    let categoryTitle = TextBlock(FontSize = 28.0, FontWeight = FontWeight.Black)

    let groupKey (target: CleanTarget) =
        sprintf "%A|%s|%s" target.Category target.SourceFile (target.Name.Trim().ToLowerInvariant())

    let formatBytes bytes =
        ByteSize.FromBytes(float bytes).ToString()

    let targetsForCurrentCategory () =
        match currentCategory with
        | Some cat -> CleanTargets.getAllTargets() |> List.filter (fun t -> t.Category = cat)
        | None -> CleanTargets.getAllTargets()

    let showSelected () =
        selectionTxt.Text <- sprintf "SELECTED: %d / %d" (shownRows |> List.filter _.Selected |> List.length) shownRows.Length

    let selectedTargetsForCurrentCategory () =
        targetsForCurrentCategory()
        |> List.filter (fun t -> selectedGroups.Contains(groupKey t))

    do
        this.Title <- "Plumbyr"
        this.RequestedThemeVariant <- Avalonia.Styling.ThemeVariant.Dark
        try
            use icon = AppFiles.openRead "Assets/icon.png"
            this.Icon <- WindowIcon(icon)
        with ex ->
            Log.Warning(ex, "Unable to load the window icon")
        this.Width <- 1200.0; this.Height <- 850.0
        // Small enough for a laptop at 125% scaling.
        this.MinWidth <- 1000.0; this.MinHeight <- 600.0
        this.WindowStartupLocation <- WindowStartupLocation.CenterScreen

        // Resolve Synthora theme resources once (the app always runs in Dark mode,
        // so a one-time static lookup is sufficient - no need for reactive DynamicResource
        // bindings on every element).
        let brush      = PageKit.brush
        let windowBg   = PageKit.windowBackground ()
        let cardBg     = PageKit.cardBackground ()
        let textLow    = brush "ThemeForegroundLowBrush"
        let primary    = brush "PrimaryBrush"
        let success    = brush "SuccessBrush"
        let warning    = brush "WarningBrush"
        let solidButtonTheme = PageKit.buttonTheme true
        let borderlessButtonTheme = PageKit.theme "BorderlessButtonTheme"

        this.Background <- windowBg
        this.ExtendClientAreaToDecorationsHint <- false
        this.WindowDecorations <- WindowDecorations.Full
        this.TransparencyLevelHint <- [| WindowTransparencyLevel.None |]
        this.TransparencyBackgroundFallback <- Brushes.Black

        // Initialize History
        let historyPath = Path.Combine(AppFiles.dataDirectory(), "plumbyr_history.db")
        CleaningHistory.GetInstance().Initialize(historyPath)

        // Pane header: logo, title, subtitle
        let header = StackPanel(Margin = Thickness(20.0, 40.0, 20.0, 30.0))
        try
            use icon = AppFiles.openRead "Assets/icon.png"
            let logo = new Bitmap(icon)
            this.Closed.Add(fun _ -> logo.Dispose())
            header.Children.Add(Image(Source = logo, Width = 82.0, Height = 82.0, HorizontalAlignment = HorizontalAlignment.Center, Margin = Thickness(0.0, 0.0, 0.0, 12.0)))
        with ex ->
            Log.Warning(ex, "Unable to load the header icon")
        header.Children.Add(TextBlock(Text = "PLUMBYR", FontSize = 24.0, FontWeight = FontWeight.Black, HorizontalAlignment = HorizontalAlignment.Center))
        let subtitle = TextBlock(Text = "Plumbing Linked Universal Maintenance & Binary Yield Reclaimer", FontSize = 10.0, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 210.0)
        subtitle.Foreground <- textLow
        header.Children.Add(subtitle)

        let makeNavHeader (text: string) (svgData: string) =
            let stack = StackPanel(Orientation = Orientation.Horizontal, Spacing = 12.0)
            stack.Children.Add(PathIcon(Data = Geometry.Parse(svgData), Width = 18.0, Height = 18.0))
            stack.Children.Add(TextBlock(Text = text, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold))
            stack :> obj

        let makeNavItem (text: string) (svgData: string) (content: Control) (key: NavKey) =
            let item = TreeMenuItem(Content = content)
            item.Header <- makeNavHeader text svgData
            item.Tag <- box key
            item

        // Fills a page in when its item is selected. `page` runs on every visit: it builds the
        // page the first time, and rescans if the page still needs it.
        let pages = Dictionary<NavKey, ContentControl * (unit -> Control)>()
        let makePageItem text svgData key (page: unit -> Control) =
            let host = ContentControl()
            pages[key] <- (host, page)
            makeNavItem text svgData host key
        let fillPage key =
            match pages.TryGetValue key with
            | true, (host, page) ->
                try
                    let content = page()
                    if not (Object.ReferenceEquals(host.Content, content)) then host.Content <- content
                with ex ->
                    Log.Error(ex, "Could not open page {Page}", key)
                    host.Content <- TextBlock(Text = "This page couldn't be opened: " + ex.Message, TextWrapping = TextWrapping.Wrap, Margin = Thickness(30.0))
            | _ -> ()

        // Dashboard View Setup
        let dashGrid = Grid(RowDefinitions = RowDefinitions("Auto,Auto,*"), Margin = Thickness(30.0))
        let welcomeHeader = StackPanel(Margin = Thickness(0.0, 0.0, 0.0, 30.0))
        welcomeHeader.Children.Add(TextBlock(Text = "System Overview", FontSize = 42.0, FontWeight = FontWeight.Black))
        let welcomeSub = TextBlock(Text = "Your hardware, how full it is, and what Plumbyr has cleaned.", FontSize = 16.0)
        welcomeSub.Foreground <- textLow
        welcomeHeader.Children.Add(welcomeSub)
        Grid.SetRow(welcomeHeader, 0)

        let statsRow = Grid(ColumnDefinitions = ColumnDefinitions("*,*,*"), Margin = Thickness(0.0, 0.0, 0.0, 30.0))
        let createStatCard title (color: IBrush) =
            let card = Border(Background = cardBg, CornerRadius = CornerRadius(12.0), Margin = Thickness(5.0), Padding = Thickness(25.0))
            let stack = StackPanel(Spacing = 8.0)
            let titleTxt = TextBlock(Text = title, FontSize = 12.0, FontWeight = FontWeight.Bold, Foreground = textLow)
            let valTxt = TextBlock(FontSize = 28.0, FontWeight = FontWeight.Black, Foreground = color)
            let noteTxt = TextBlock(FontSize = 12.0, Foreground = textLow, TextWrapping = TextWrapping.Wrap)
            stack.Children.AddRange [titleTxt; valTxt; noteTxt]
            card.Child <- stack
            (card, valTxt, noteTxt)

        let (reclaimCard, reclaimVal, reclaimNote) = createStatCard "SPACE RECLAIMED" primary
        let (filesCard, filesVal, filesNote) = createStatCard "FILES REMOVED" success
        let (lastCard, lastVal, lastNote) = createStatCard "LAST CLEANUP" warning

        Grid.SetColumn(reclaimCard, 0); statsRow.Children.Add(reclaimCard)
        Grid.SetColumn(filesCard, 1); statsRow.Children.Add(filesCard)
        Grid.SetColumn(lastCard, 2); statsRow.Children.Add(lastCard)
        Grid.SetRow(statsRow, 1)

        /// All-time totals from the cleanup history. Call after each cleanup.
        let showHistory () =
            let history = CleaningHistory.GetInstance()
            let total = history.GetStatsOverall()
            reclaimVal.Text <- formatBytes total.TotalBytesFreed
            reclaimNote.Text <- sprintf "Across %d cleanup%s" total.SessionCount (if total.SessionCount = 1 then "" else "s")
            filesVal.Text <- total.TotalFilesDeleted.ToString("N0")
            filesNote.Text <- sprintf "And %s folders" (total.TotalFoldersDeleted.ToString("N0"))
            match history.GetRecentSessions 1 with
            | [] ->
                lastVal.Text <- "Never"
                lastNote.Text <- "Open a cleanup page and select Analyze to start"
            | last :: _ ->
                lastVal.Text <-
                    match (DateTime.Today - last.Timestamp.Date).Days with
                    | days when days <= 0 -> "Today"
                    | 1 -> "Yesterday"
                    | days when days < 31 -> sprintf "%d days ago" days
                    | _ -> last.Timestamp.ToString("d")
                lastNote.Text <- sprintf "%s freed on %s" (formatBytes last.BytesFreed) (last.Timestamp.ToString("g"))
        showHistory()

        let infoGrid = Grid(ColumnDefinitions = ColumnDefinitions("*,*"))
        let leftInfo = Border(Background = cardBg, CornerRadius = CornerRadius(12.0), Margin = Thickness(0.0, 0.0, 10.0, 0.0), Padding = Thickness(30.0))
        let hardwareStack = StackPanel(Spacing = 15.0)
        let hardwareTitle = TextBlock(Text = "HARDWARE SPECIFICATIONS", FontSize = 14.0, FontWeight = FontWeight.Bold, Margin = Thickness(0.0, 0.0, 0.0, 15.0))
        hardwareTitle.Foreground <- textLow
        hardwareStack.Children.Add(hardwareTitle)

        let createInfoLine label value =
            let grid = Grid(ColumnDefinitions = ColumnDefinitions("140,*"))
            let lbl = TextBlock(Text = label, FontSize = 14.0)
            lbl.Foreground <- textLow
            let valTxt = TextBlock(Text = value, FontWeight = FontWeight.SemiBold, FontSize = 14.0, TextWrapping = TextWrapping.Wrap)
            Grid.SetColumn(lbl, 0); grid.Children.Add(lbl)
            Grid.SetColumn(valTxt, 1); grid.Children.Add(valTxt)
            (grid, valTxt)

        let (osGrid, osVal) = createInfoLine "OS Version" "Loading..."
        let (cpuGrid, cpuVal) = createInfoLine "CPU" "Loading..."
        let (ramGrid, ramVal) = createInfoLine "Memory" "Loading..."
        let (gpuGrid, gpuVal) = createInfoLine "GPU" "Loading..."

        let dumpBtn = Button(Content = "GENERATE FULL DXDIAG DUMP", HorizontalAlignment = HorizontalAlignment.Stretch, Height = 60.0, Margin = Thickness(0.0, 30.0, 0.0, 0.0))

        hardwareStack.Children.AddRange [osGrid; cpuGrid; ramGrid; gpuGrid; dumpBtn]
        leftInfo.Child <- ScrollViewer(Content = hardwareStack)
        Grid.SetColumn(leftInfo, 0)

        let rightInfo = Border(Background = cardBg, CornerRadius = CornerRadius(12.0), Margin = Thickness(10.0, 0.0, 0.0, 0.0), Padding = Thickness(30.0))
        let usageStack = StackPanel(Spacing = 15.0)
        usageStack.Children.Add(TextBlock(Text = "MEMORY AND DRIVES", FontSize = 14.0, FontWeight = FontWeight.Bold, Foreground = textLow, Margin = Thickness(0.0, 0.0, 0.0, 5.0)))
        let createUsageRow name =
            let labels = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"))
            let detail = TextBlock(FontSize = 13.0, Foreground = textLow, Text = "Loading...")
            Grid.SetColumn(detail, 1)
            labels.Children.AddRange [TextBlock(Text = name, FontSize = 14.0, FontWeight = FontWeight.SemiBold); detail]
            let bar = ProgressBar(Height = 8.0, MinWidth = 0.0, Minimum = 0.0, Maximum = 100.0, HorizontalAlignment = HorizontalAlignment.Stretch)
            let show (used: uint64) (total: uint64) =
                let percent = if total = 0uL then 0.0 else float used * 100.0 / float total
                bar.Value <- percent
                // Nearly full is worth noticing.
                bar.Foreground <- if percent >= 90.0 then warning else primary
                detail.Text <- sprintf "%s free of %s" (SystemInfo.formatBytes (total - used)) (SystemInfo.formatBytes total)
            let row = StackPanel(Spacing = 6.0)
            row.Children.AddRange [labels; bar]
            (row, show)
        let (memoryRow, showMemory) = createUsageRow "Memory"
        let driveRows = StackPanel(Spacing = 15.0)
        usageStack.Children.AddRange [memoryRow; driveRows]

        let quickActions = WrapPanel(Orientation = Orientation.Horizontal, Margin = Thickness(0.0, 10.0, 0.0, 0.0))
        let quickAction (text: string) =
            let button = Button(Content = text, Margin = Thickness(0.0, 0.0, 10.0, 10.0), Padding = Thickness(14.0, 8.0))
            quickActions.Children.Add(button)
            button
        let cleanupAction = quickAction "Open System Cleanup"
        let spaceMapAction = quickAction "Open Space map"
        let driversAction = quickAction "Open Drivers"
        let startupAction = quickAction "Open Startup"
        usageStack.Children.Add(quickActions)
        rightInfo.Child <- ScrollViewer(Content = usageStack)

        // Memory every 5 seconds and drives once a minute, only while the Dashboard is on screen.
        let usageTimer = DispatcherTimer(Interval = TimeSpan.FromSeconds(5.0))
        let mutable usageTicks = 0
        let mutable readingUsage = false
        let refreshUsage includeDrives =
            if not readingUsage then
                readingUsage <- true
                // Off the UI thread: a sleeping drive can take seconds to answer.
                Task.Run(fun () ->
                    let memory = SystemInfo.getMemoryUse()
                    let drives = if includeDrives then Some (SystemInfo.getDriveUse()) else None
                    Dispatcher.UIThread.Post(fun () ->
                        readingUsage <- false
                        memory |> Option.iter (fun (used, total) -> showMemory used total)
                        drives |> Option.iter (fun drives ->
                            driveRows.Children.Clear()
                            for (name, used, total) in drives do
                                let (row, show) = createUsageRow ("Drive " + name)
                                show used total
                                driveRows.Children.Add(row)))) |> ignore
        usageTimer.Tick.Add(fun _ ->
            if this.WindowState <> WindowState.Minimized then
                usageTicks <- usageTicks + 1
                refreshUsage (usageTicks % 12 = 0))
        this.Closed.Add(fun _ -> usageTimer.Stop())
        let setDashboardVisible visible =
            if visible then
                usageTicks <- 0
                refreshUsage true
                usageTimer.Start()
            else usageTimer.Stop()
        Grid.SetColumn(rightInfo, 1)

        infoGrid.Children.AddRange [leftInfo; rightInfo]
        Grid.SetRow(infoGrid, 2)
        dashGrid.Children.AddRange [welcomeHeader; statsRow; infoGrid]
        dashboardView.Content <- dashGrid

        // Command Center
        let logGrid = Grid(RowDefinitions = RowDefinitions("Auto,Auto,*"), Margin = Thickness(30.0))
        let titleRow = StackPanel(Orientation = Orientation.Horizontal, Spacing = 12.0, Margin = Thickness(0.0, 0.0, 0.0, 12.0))
        titleRow.Children.Add(TextBlock(Text = "Command Center", FontSize = 32.0, FontWeight = FontWeight.Black))
        titleRow.Children.Add(Tag(Content = "ADMINISTRATOR", TagType = TagType.Success, IsSolid = true, VerticalAlignment = VerticalAlignment.Center))

        let terminalActions = WrapPanel(Orientation = Orientation.Horizontal)
        let createTerminalAction text = PageKit.actionButton text ""
        let helpQuickBtn = createTerminalAction "📖 Shortcuts"
        let flushDnsQuickBtn = createTerminalAction "⚡ Flush DNS"
        let dismHealthQuickBtn = createTerminalAction "🛡️ DISM Health"
        let topProcQuickBtn = createTerminalAction "🔍 Top Processes"
        let batteryQuickBtn = createTerminalAction "🔋 Battery Report"
        let clearLogBtn = createTerminalAction "🧹 Clear"
        terminalActions.Children.AddRange [helpQuickBtn; flushDnsQuickBtn; dismHealthQuickBtn; topProcQuickBtn; batteryQuickBtn; clearLogBtn]
        Grid.SetRow(terminalActions, 1)

        let shortcutList = Grid(ColumnDefinitions = ColumnDefinitions("Auto,Auto"), Margin = Thickness(8.0))
        for name, description in
            [ for item in PromptShortcuts.all do yield item.Name, item.Description
              yield "ps <command>", "Run a PowerShell command"
              yield "help", "List the Windows commands" ] do
            let row = shortcutList.RowDefinitions.Count
            shortcutList.RowDefinitions.Add(RowDefinition(GridLength.Auto))
            let nameText = TextBlock(Text = name, FontFamily = FontFamily("Consolas"), Foreground = PageKit.consoleText (), Margin = Thickness(0.0, 3.0, 24.0, 3.0))
            let descriptionText = TextBlock(Text = description, Margin = Thickness(0.0, 3.0))
            Grid.SetRow(nameText, row)
            Grid.SetRow(descriptionText, row)
            Grid.SetColumn(descriptionText, 1)
            shortcutList.Children.AddRange [nameText; descriptionText]
        helpQuickBtn.Flyout <- Flyout(Content = shortcutList, Placement = PlacementMode.BottomEdgeAlignedLeft)

        let commandPrompt = new CommandPrompt()
        this.Closed.Add(fun _ -> (commandPrompt :> IDisposable).Dispose())

        // What Plumbyr itself reports, apart from the prompt.
        let logEditor = TextEditor(Background = PageKit.consoleBackground (), Foreground = PageKit.consoleText (), FontSize = 13.0, FontFamily = FontFamily("Consolas"), IsReadOnly = true, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible, WordWrap = true)
        logEditor.Options.EnableRectangularSelection <- true
        logEditor.Options.EnableTextDragDrop <- true
        // Otherwise following the newest line scrolls past it and hides the lines before it.
        logEditor.Options.AllowScrollBelowDocument <- false

        let consoleFrame content =
            Border(Child = content, Background = PageKit.consoleBackground (), BorderBrush = PageKit.consoleBorder (),
                   BorderThickness = Thickness(1.0), CornerRadius = CornerRadius(6.0), Padding = Thickness(8.0), Margin = Thickness(0.0, 8.0, 0.0, 0.0))
        let promptTab = TabItem(Header = "Command Prompt", Content = consoleFrame commandPrompt.Control)
        let logTab = TabItem(Header = "Activity log", Content = consoleFrame logEditor)
        let commandTabs = TabControl(Theme = PageKit.theme "SegmentedTabControlTheme")
        commandTabs.Items.Add(promptTab) |> ignore
        commandTabs.Items.Add(logTab) |> ignore
        Grid.SetRow(commandTabs, 2)
        // Ready to type into. Later, because the click that opens the tab takes the focus first.
        let focusPrompt () =
            Dispatcher.UIThread.Post((fun () -> if commandPrompt.Control.IsEffectivelyVisible then commandPrompt.Focus()), DispatcherPriority.Background)
        commandTabs.SelectionChanged.Add(fun _ -> focusPrompt ())

        logGrid.Children.AddRange [titleRow; terminalActions; commandTabs]
        terminalView.Content <- logGrid

        // Cleaner View
        let cleanerMain = Grid(RowDefinitions = RowDefinitions("Auto,*,Auto"), Margin = Thickness(30.0))
        let headerGrid = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), Margin = Thickness(0.0, 0.0, 0.0, 22.0))
        categoryTitle.Margin <- Thickness(0.0, 0.0, 0.0, 4.0); categoryTitle.FontSize <- 32.0
        let titleStack = StackPanel(Spacing = 4.0)
        titleStack.Children.Add(categoryTitle)
        let cleanerSub = TextBlock(Text = "Analyze measures every group here; Clean selected removes only the checked ones.", FontSize = 14.0, TextWrapping = TextWrapping.Wrap)
        cleanerSub.Foreground <- textLow
        titleStack.Children.Add(cleanerSub)
        Grid.SetColumn(titleStack, 0)
        let headerStats = StackPanel(Orientation = Orientation.Horizontal, Spacing = 18.0, VerticalAlignment = VerticalAlignment.Center)
        foundItemsTxt.Text <- "FOUND: 0 ITEMS"
        foundItemsTxt.Foreground <- textLow
        selectionTxt.Text <- "SELECTED: 0"
        selectionTxt.Foreground <- textLow
        headerStats.Children.AddRange [foundItemsTxt; selectionTxt]
        Grid.SetColumn(headerStats, 1)
        headerGrid.Children.AddRange [titleStack; headerStats]
        Grid.SetRow(headerGrid, 0)

        let cleanGrid = Grid(ColumnDefinitions = ColumnDefinitions("*,250"))
        let listContainer = Grid(RowDefinitions = RowDefinitions("Auto,*"))
        let listHeader = Grid(ColumnDefinitions = ColumnDefinitions("*,90,65"), Margin = Thickness(0.0, 0.0, 8.0, 8.0))
        let cleanerColTxt = TextBlock(Text = "Cleaner", FontWeight = FontWeight.Bold, FontSize = 12.0)
        cleanerColTxt.Foreground <- textLow
        listHeader.Children.Add(cleanerColTxt)
        let sizeHeader = TextBlock(Text = "Size", FontWeight = FontWeight.Bold, FontSize = 12.0, HorizontalAlignment = HorizontalAlignment.Right)
        sizeHeader.Foreground <- textLow
        Grid.SetColumn(sizeHeader, 1); listHeader.Children.Add(sizeHeader)
        let filesHeader = TextBlock(Text = "Files", FontWeight = FontWeight.Bold, FontSize = 12.0, HorizontalAlignment = HorizontalAlignment.Right)
        filesHeader.Foreground <- textLow
        Grid.SetColumn(filesHeader, 2); listHeader.Children.Add(filesHeader)
        Grid.SetRow(listHeader, 0)
        targetsList.ItemTemplate <- CleanerCard.template.Value
        let scroll = ScrollViewer(Content = targetsList)
        Grid.SetRow(scroll, 1)
        listContainer.Children.AddRange [listHeader; scroll]
        Grid.SetColumn(listContainer, 0)

        let actionPanel = StackPanel(Spacing = 14.0, Margin = Thickness(24.0, 0.0, 0.0, 0.0))
        let createPillBtn text (variant: string) =
            let btn = Button(Content = text, Height = 52.0, HorizontalAlignment = HorizontalAlignment.Stretch, FontWeight = FontWeight.Bold, FontSize = 15.0, Theme = PageKit.buttonTheme (variant <> ""))
            if variant <> "" then btn.Classes.Add(variant)
            btn
        let scanBtn = createPillBtn "Analyze" "Primary"
        let executeBtn = createPillBtn "Clean selected" "Success"
        let selectAllBtn = createPillBtn "Select all" ""
        let selectNoneBtn = createPillBtn "Select none" ""
        let summaryPanel = Border(Background = cardBg, CornerRadius = CornerRadius(8.0), Padding = Thickness(16.0), Margin = Thickness(0.0, 10.0, 0.0, 0.0))
        let summaryStack = StackPanel(Spacing = 8.0)
        summaryStack.Children.Add(TextBlock(Text = "Scan Summary", FontWeight = FontWeight.Bold, FontSize = 14.0))
        actionStatusTxt.Text <- "Analyze first to calculate real reclaimable space."
        actionStatusTxt.Foreground <- textLow
        summaryStack.Children.Add(actionStatusTxt)
        summaryPanel.Child <- summaryStack
        actionPanel.Children.AddRange [scanBtn; executeBtn; selectAllBtn; selectNoneBtn; summaryPanel]
        // Scrolls in a short window, so no button is cut off.
        let actionScroll = ScrollViewer(Content = actionPanel)
        Grid.SetColumn(actionScroll, 1)
        cleanGrid.Children.AddRange [listContainer :> Control; actionScroll]
        Grid.SetRow(cleanGrid, 1)

        let bottomStats = Border(Background = cardBg, CornerRadius = CornerRadius(8.0), Height = 58.0, Margin = Thickness(0.0, 22.0, 0.0, 0.0))
        let bottomStack = StackPanel(Orientation = Orientation.Horizontal, Spacing = 40.0, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center)
        totalFreedTxt.Text <- "RECLAIMABLE: 0 B"; totalFreedTxt.Foreground <- primary; totalFreedTxt.FontSize <- 16.0; totalFreedTxt.FontWeight <- FontWeight.Bold
        totalFilesTxt.Text <- "FILES: 0"; totalFilesTxt.Foreground <- textLow; totalFilesTxt.FontSize <- 16.0; totalFilesTxt.FontWeight <- FontWeight.Bold
        bottomStack.Children.AddRange [totalFreedTxt; totalFilesTxt]
        bottomStats.Child <- bottomStack
        Grid.SetRow(bottomStats, 2)
        cleanerMain.Children.AddRange [headerGrid; cleanGrid; bottomStats]
        cleanerView.Content <- cleanerMain

        // UI Logic
        let logFeed =
            LogFeed(fun batch ->
                logEditor.AppendText batch
                // Keep the newest lines. Trimming well below the limit avoids doing it every time.
                let document = logEditor.Document
                if document.TextLength > 200000 then
                    document.Remove(0, document.GetLineByOffset(document.TextLength - 150000).Offset)
                logEditor.ScrollToEnd())
        let writeToLog (msg: string) = logFeed.Add msg

        // ScanEngine logs everything it reports via OnFileProcessed through Serilog too, so the
        // terminal is fed by the TerminalSink alone; subscribing writeToLog here would double it.
        AppLogging.attachUi writeToLog

        Log.Information("Plumbyr Started")

        // Real-time Stats during Purge. Fires once per file, so refreshes are capped at ~10/s;
        // posting every one floods the dispatcher and freezes the window on large purges.
        let statsRefresh = Stopwatch.StartNew()
        scanEngine.OnFileProcessed.Add(fun _ ->
            if statsRefresh.ElapsedMilliseconds >= 100L then
                statsRefresh.Restart()
                Dispatcher.UIThread.Post(fun () ->
                    let s = scanEngine.GetStats()
                    let freedSize = ByteSize.FromBytes(float s.BytesFreed)
                    totalFreedTxt.Text <- sprintf "RECLAIMED: %s" (freedSize.ToString())
                    totalFilesTxt.Text <- sprintf "FILES PURGED: %d" s.FilesDeleted
                )
        )

        // BrowserAnalysisView's "Open cleanup rules" button needs to jump into the cleaner
        // view pre-filtered to browser-cache targets; the nav items it depends on don't exist
        // yet, so it's wired up via this mutable indirection once they're built below.
        let mutable openCleanupFromBrowsers : unit -> unit = fun () -> ()
        let mutable openRecoveredFiles: unit -> unit = fun () -> ()

        // Pages are built when first opened. One that was never opened has no work to wait for
        // when the window closes, and nothing to dispose.
        let lazyPage (create: unit -> 'View when 'View :> IDisposable) (tryClose: 'View -> bool) =
            let page = Lazy<'View>(create, LazyThreadSafetyMode.None)
            this.Closing.Add(fun args -> if page.IsValueCreated && not (tryClose page.Value) then args.Cancel <- true)
            this.Closed.Add(fun _ -> if page.IsValueCreated then page.Value.Dispose())
            page
        let closeWindow () = this.Close()
        let browserAnalysis = lazyPage (fun () -> new BrowserAnalysisView(writeToLog, fun () -> openCleanupFromBrowsers())) (fun _ -> true)
        let spaceMapPage = lazyPage (fun () -> new SpaceMapView(writeToLog, this.StorageProvider)) (fun _ -> true)
        // One view behind both Sources and Recovered files.
        let recoveryPages = lazyPage (fun () -> new RecoveryView(writeToLog, this.StorageProvider, fun () -> openRecoveredFiles())) (fun view -> view.TryClose closeWindow)
        let driversPage = lazyPage (fun () -> new DriversView(writeToLog, this.StorageProvider)) (fun view -> view.TryClose closeWindow)
        let optimizePage = lazyPage (fun () -> new OptimizeView(writeToLog)) (fun view -> view.TryClose closeWindow)
        // Pages built on Tidy's retained engine (plumbyr/Tidy). Each waits for a running
        // uninstall, compaction or Windows cleanup step before the window closes.
        let windowsLeftoversPage = lazyPage (fun () -> new WindowsLeftoversView(writeToLog)) (fun view -> view.TryClose closeWindow)
        let virtualDisksPage = lazyPage (fun () -> new VirtualDisksView(writeToLog)) (fun view -> view.TryClose closeWindow)
        let installedAppsPage = lazyPage (fun () -> new InstalledAppsView(writeToLog)) (fun view -> view.TryClose closeWindow)
        let startupPage = lazyPage (fun () -> new StartupView(writeToLog)) (fun _ -> true)
        // The controller exists from the start: the sidebar countdown and window closing use it.
        // The page loads the saved settings into it, so open the page before starting monitoring.
        let sleepPlatform = SleepPlatform.WindowsSleepPlatform(writeToLog) :> ISleepPlatform
        let sleepController = new SleepController(sleepPlatform, writeToLog)
        let sleepPage =
            lazyPage (fun () ->
                let view = new SleepView(sleepController, writeToLog, Path.Combine(AppFiles.dataDirectory(), "sleep-settings.json"))
                async {
                    try
                        let! enabled = SleepPlatform.startupEnabled() |> Async.AwaitTask
                        view.SetStartupState(enabled)
                    with ex -> writeToLog ("Could not query sleep sign-in preference: " + ex.Message)
                } |> Async.StartImmediate
                view) (fun _ -> true)
        this.Closed.Add(fun _ -> if not sleepPage.IsValueCreated then (sleepController :> IDisposable).Dispose())

        // Navigation: a Synthora TreeMenu replaces the hand-rolled sidebar + view switcher.
        // Selecting an item both shows its Content and (via SelectionChanged below) triggers
        // the equivalent side effects the old button-click handlers used to run.
        let dashItem    = makeNavItem "Dashboard" DASH_SVG dashboardView NavDashboard
        let spaceMapItem = makePageItem "Space map" SPACE_MAP_SVG NavSpaceMap (fun () -> spaceMapPage.Value)
        let sourcesItem = makePageItem "Sources" SYS_SVG NavRecoverySources (fun () -> recoveryPages.Value.RefreshIfEmpty(); recoveryPages.Value.SourcesPage)
        let recoveredItem = makePageItem "Recovered files" RECOVERED_FILES_SVG NavRecoveredFiles (fun () -> recoveryPages.Value.ResultsPage)
        let termItem    = makeNavItem "Command Center" TERM_SVG terminalView NavTerminal
        let sysItem     = makeNavItem "System Cleanup" SYS_SVG cleanerView (NavCleaner SystemTemporary)
        let browserItem = makePageItem "Browsers" BROWSER_SVG NavBrowsers (fun () -> browserAnalysis.Value)
        let browserCleanupItem = makeNavItem "Browser Cleanup" CLEAN_SVG cleanerView (NavCleaner BrowserCache)
        let appsItem    = makeNavItem "Applications" APPS_SVG cleanerView (NavCleaner ApplicationCache)
        let devToolsItem = makeNavItem "Developer tools" DEV_TOOLS_SVG cleanerView (NavCleaner DevelopmentTools)
        let privacyItem = makeNavItem "Privacy Data" PRIVACY_SVG cleanerView (NavCleaner PrivacyData)
        let gameItem    = makeNavItem "Gaming & GPU" GAME_SVG cleanerView (NavCleaner GamingCache)
        let leftoversItem = makePageItem "Windows leftovers" LEFTOVERS_SVG NavWindowsLeftovers (fun () -> windowsLeftoversPage.Value)
        let virtualDisksItem = makePageItem "WSL & Docker" VIRTUAL_DISKS_SVG NavVirtualDisks (fun () -> virtualDisksPage.Value.ScanIfNeeded(); virtualDisksPage.Value)
        let installedAppsItem = makePageItem "Installed apps" INSTALLED_APPS_SVG NavInstalledApps (fun () -> installedAppsPage.Value.ScanIfNeeded(); installedAppsPage.Value)
        let startupItem = makePageItem "Startup" STARTUP_SVG NavStartup (fun () -> startupPage.Value.ScanIfNeeded(); startupPage.Value)
        let driverItem  = makePageItem "Drivers" DRIVER_SVG NavDrivers (fun () -> driversPage.Value)
        let optimizeItem = makePageItem "Optimize" OPTIMIZE_SVG NavOptimize (fun () -> optimizePage.Value)
        let sleepItem = makePageItem "Sleep" HIST_SVG NavSleep (fun () -> sleepPage.Value)

        let treeMenu = TreeMenu(Header = "PLUMBYR", HeaderBackground = windowBg)
        treeMenu.PaneHeader <- header
        treeMenu.Items.Add(dashItem) |> ignore
        treeMenu.Items.Add(spaceMapItem) |> ignore
        treeMenu.Items.Add(sourcesItem) |> ignore
        treeMenu.Items.Add(recoveredItem) |> ignore
        openRecoveredFiles <- fun () -> treeMenu.SelectedItem <- recoveredItem
        treeMenu.Items.Add(termItem) |> ignore
        treeMenu.Items.Add(sysItem) |> ignore
        treeMenu.Items.Add(browserItem) |> ignore
        treeMenu.Items.Add(browserCleanupItem) |> ignore
        treeMenu.Items.Add(appsItem) |> ignore
        treeMenu.Items.Add(devToolsItem) |> ignore
        treeMenu.Items.Add(privacyItem) |> ignore
        treeMenu.Items.Add(gameItem) |> ignore
        treeMenu.Items.Add(leftoversItem) |> ignore
        treeMenu.Items.Add(virtualDisksItem) |> ignore
        treeMenu.Items.Add(installedAppsItem) |> ignore
        treeMenu.Items.Add(startupItem) |> ignore
        treeMenu.Items.Add(driverItem) |> ignore
        treeMenu.Items.Add(optimizeItem) |> ignore
        treeMenu.Items.Add(sleepItem) |> ignore
        let sleepCloseSubscription = SleepWindowLifetime.attach this sleepController (fun () -> treeMenu.SelectedItem <- sleepItem) writeToLog
        this.Closed.Add(fun _ -> sleepCloseSubscription.Dispose())

        let runExportHistory () =
            async {
                let options = FilePickerSaveOptions(
                    Title = "Export the activity log",
                    SuggestedFileName = "plumbyr_logs.txt",
                    DefaultExtension = "txt",
                    FileTypeChoices = [| FilePickerFileType("Text Files", Patterns = [| "*.txt" |]) |])

                let! file = this.StorageProvider.SaveFilePickerAsync(options) |> Async.AwaitTask

                if box file <> null then
                    try
                        logFeed.Flush()
                        let logs = logEditor.Text
                        use! stream = file.OpenWriteAsync() |> Async.AwaitTask
                        use sw = new StreamWriter(stream)
                        sw.WriteLine("PLUMBYR ACTIVITY LOG")
                        sw.WriteLine(sprintf "Generated on: %O" DateTime.Now)
                        sw.WriteLine("==========================================")
                        sw.Write(logs)

                        Dispatcher.UIThread.Post(fun () ->
                            treeMenu.SelectedItem <- termItem
                            commandTabs.SelectedItem <- logTab
                            writeToLog (sprintf "Activity log exported to: %s" file.Name)
                            writeToLog "--- EXPORT COMPLETE ---"
                            PageKit.tip this (sprintf "Logs exported to %s" file.Name))
                    with ex ->
                        Dispatcher.UIThread.Post(fun () ->
                            writeToLog (sprintf "ERROR EXPORTING LOGS: %s" ex.Message)
                            PageKit.tipError this "The logs could not be exported.")
            } |> Async.StartImmediate

        // Export History lives in the pane footer since it's an action, not a page.
        let exportBtn = Button(Theme = borderlessButtonTheme, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = Thickness(15.0, 6.0, 15.0, 15.0))
        exportBtn.Content <- makeNavHeader "Export History" HIST_SVG
        let paneFooter = StackPanel(Spacing = 6.0)
        let sleepCountdownText = TextBlock(TextWrapping = TextWrapping.Wrap, Margin = Thickness(15.0, 0.0), IsVisible = false)
        let cancelSleep = Button(Content = "Cancel sleep", Margin = Thickness(15.0, 0.0), IsVisible = false)
        cancelSleep.Click.Add(fun _ -> sleepController.CancelSleep() |> ignore)
        let sleepBannerSubscription = sleepController.Changed.Subscribe(fun state ->
            Dispatcher.UIThread.Post(fun () ->
                sleepCountdownText.IsVisible <- state.Countdown.IsSome
                cancelSleep.IsVisible <- state.Countdown.IsSome
                sleepCountdownText.Text <- state.Countdown |> Option.map (sprintf "QuickOff sleep in %d seconds") |> Option.defaultValue ""))
        this.Closed.Add(fun _ -> sleepBannerSubscription.Dispose())
        paneFooter.Children.AddRange [sleepCountdownText; cancelSleep; exportBtn]
        treeMenu.PaneFooter <- paneFooter
        exportBtn.Click.Add(fun _ -> runExportHistory())

        openCleanupFromBrowsers <- fun () -> treeMenu.SelectedItem <- browserCleanupItem

        let categoryTitleFor = function
            | SystemTemporary -> "SYSTEM CLEANUP"
            | ApplicationCache -> "APP CLEANUP"
            | DevelopmentTools -> "DEVELOPER TOOLS"
            | GamingCache -> "GAMING & GPU"
            | BrowserCache -> "BROWSER CLEANUP"
            | PrivacyData -> "PRIVACY DATA"
            | _ -> "SYSTEM CLEANUP"

        treeMenu.SelectionChanged.Add(fun _ ->
            match treeMenu.SelectedItem with
            | :? TreeMenuItem as item ->
                match item.Tag with
                | :? NavKey as key ->
                    fillPage key
                    setDashboardVisible (key = NavDashboard)
                    match key with
                    | NavDashboard ->
                        currentCategory <- None
                        categoryTitle.Text <- "DASHBOARD"
                    | NavTerminal ->
                        currentCategory <- None
                        categoryTitle.Text <- "COMMAND CENTER"
                        focusPrompt ()
                    | NavCleaner cat ->
                        currentCategory <- Some cat
                        categoryTitle.Text <- categoryTitleFor cat
                        this.PopulateTargets()
                    | NavBrowsers ->
                        currentCategory <- None
                        categoryTitle.Text <- "BROWSER ANALYSIS"
                    | NavSpaceMap ->
                        currentCategory <- None
                        categoryTitle.Text <- "SPACE MAP"
                    | NavRecoverySources ->
                        currentCategory <- None
                        categoryTitle.Text <- "SOURCES"
                    | NavRecoveredFiles ->
                        currentCategory <- None
                        categoryTitle.Text <- "RECOVERED FILES"
                    | NavWindowsLeftovers ->
                        currentCategory <- None
                        categoryTitle.Text <- "WINDOWS LEFTOVERS"
                    | NavVirtualDisks ->
                        currentCategory <- None
                        categoryTitle.Text <- "WSL & DOCKER"
                    | NavInstalledApps ->
                        currentCategory <- None
                        categoryTitle.Text <- "INSTALLED APPS"
                    | NavStartup ->
                        currentCategory <- None
                        categoryTitle.Text <- "STARTUP"
                    | NavDrivers ->
                        currentCategory <- None
                        categoryTitle.Text <- "DRIVERS"
                    | NavOptimize ->
                        currentCategory <- None
                        categoryTitle.Text <- "OPTIMIZE"
                    | NavSleep ->
                        currentCategory <- None
                        categoryTitle.Text <- "SLEEP"
                | _ -> ()
            | _ -> ())

        let selectNav (item: TreeMenuItem) = treeMenu.SelectedItem <- item
        cleanupAction.Click.Add(fun _ -> selectNav sysItem)
        spaceMapAction.Click.Add(fun _ -> selectNav spaceMapItem)
        driversAction.Click.Add(fun _ -> selectNav driverItem)
        startupAction.Click.Add(fun _ -> selectNav startupItem)

        let runInPrompt command =
            commandTabs.SelectedItem <- promptTab
            commandPrompt.Run command
        flushDnsQuickBtn.Click.Add(fun _ -> runInPrompt "flushdns")
        dismHealthQuickBtn.Click.Add(fun _ -> runInPrompt "dism-health")
        topProcQuickBtn.Click.Add(fun _ -> runInPrompt "top-cpu")
        batteryQuickBtn.Click.Add(fun _ -> runInPrompt "battery")
        clearLogBtn.Click.Add(fun _ ->
            if Object.ReferenceEquals(commandTabs.SelectedItem, logTab) then
                logFeed.Clear()
                logEditor.Clear()
            else commandPrompt.Run "cls")

        // These don't change while the app is open, so they are read once, off the UI thread.
        Task.Run(fun () ->
            try
                let info = SystemInfo.getSummary()
                Dispatcher.UIThread.Post(fun () ->
                    osVal.Text <- info.OS
                    cpuVal.Text <- info.Processor
                    ramVal.Text <- info.Memory
                    gpuVal.Text <- info.GPU)
            with ex -> Log.Warning(ex, "Could not read system information")) |> ignore

        let runSystemDiagnostics () =
            selectNav termItem
            commandTabs.SelectedItem <- logTab
            writeToLog "--- GENERATING SYSTEM DIAGNOSTICS ---"
            Thread(fun () ->
                try
                    for line in SystemInfo.formatDiagnosticsReport() do
                        writeToLog line
                    writeToLog "--- DIAGNOSTICS COMPLETE ---"
                with ex ->
                    Log.Error(ex, "System diagnostics failed")
                    writeToLog (sprintf "DIAGNOSTICS ERROR: %s" ex.Message)
            ).Start()

        dumpBtn.Click.Add(fun _ -> runSystemDiagnostics())

        selectAllBtn.Click.Add(fun _ ->
            for target in targetsForCurrentCategory() do
                selectedGroups.Add(groupKey target) |> ignore
            this.PopulateTargets()
        )

        selectNoneBtn.Click.Add(fun _ ->
            for target in targetsForCurrentCategory() do
                selectedGroups.Remove(groupKey target) |> ignore
            this.PopulateTargets()
        )

        // One analysis or cleanup at a time: they share the scan engine and its statistics.
        // This state belongs to the UI thread.
        let mutable cleanerCts : CancellationTokenSource option = None
        let mutable cleaning = false
        let mutable closeAfterCleaning = false
        let mutable windowClosed = false
        let beginCleanerWork () =
            let cts = new CancellationTokenSource()
            cleanerCts <- Some cts
            for button in [ scanBtn; executeBtn; selectAllBtn; selectNoneBtn ] do button.IsEnabled <- false
            cts
        let endCleanerWork () =
            cleanerCts |> Option.iter (fun cts -> cts.Dispose())
            cleanerCts <- None
            cleaning <- false
            for button in [ scanBtn; executeBtn; selectAllBtn; selectNoneBtn ] do button.IsEnabled <- true
            if closeAfterCleaning then
                closeAfterCleaning <- false
                this.Close()
        // A cleanup finishes the file it is on and saves its totals before the window closes.
        this.Closing.Add(fun args ->
            if cleaning then
                args.Cancel <- true
                closeAfterCleaning <- true
                actionStatusTxt.Text <- "Stopping the cleanup, then closing..."
                cleanerCts |> Option.iter (fun cts -> cts.Cancel()))
        this.Closed.Add(fun _ ->
            windowClosed <- true
            cleanerCts |> Option.iter (fun cts -> cts.Cancel()))

        scanBtn.Click.Add(fun _ ->
          if cleanerCts.IsNone then
            let cts = beginCleanerWork()
            actionStatusTxt.Text <- "Analyzing every group on this page..."
            writeToLog "--- STARTING CLEANER ANALYSIS ---"
            // Every group is measured, ticked or not, so "Check first" and privacy groups show
            // their size before anyone ticks them; only the ticked ones count as reclaimable.
            let targets = targetsForCurrentCategory()
            let ticked = HashSet<string>(selectedGroups)
            Task.Run(fun () ->
                try
                    let results = scanEngine.AnalyzeTargets(targets, cts.Token)
                    cts.Token.ThrowIfCancellationRequested()
                    let chosen = results |> List.filter (fun r -> ticked.Contains(groupKey r.Target))
                    let bytes = chosen |> List.sumBy (fun r -> r.EstimatedBytes)
                    let files = chosen |> List.sumBy (fun r -> r.FileCount)
                    let found = chosen |> List.filter (fun r -> r.Exists) |> List.length
                    writeToLog (sprintf "ANALYSIS COMPLETE. Selected groups: %d rule paths found, %d files, %s reclaimable." found files (formatBytes bytes))
                    Dispatcher.UIThread.Post(fun () ->
                        currentScanResults <- results
                        totalFreedTxt.Text <- sprintf "RECLAIMABLE: %s" (formatBytes bytes)
                        totalFilesTxt.Text <- sprintf "FILES: %d" files
                        foundItemsTxt.Text <- sprintf "FOUND: %d PATHS" found
                        actionStatusTxt.Text <- sprintf "%s reclaimable across %d files." (formatBytes bytes) files
                        this.PopulateTargets()
                        endCleanerWork()
                    )
                with ex ->
                    if not cts.IsCancellationRequested then writeToLog (sprintf "ANALYSIS ERROR: %s" ex.Message)
                    Dispatcher.UIThread.Post(fun () ->
                        actionStatusTxt.Text <- "Analysis didn't finish. See the activity log in Command Center."
                        endCleanerWork())
            ) |> ignore
        )

        let runCleanup (targets: CleanTarget list) (pageTargets: CleanTarget list) (ct: CancellationToken) =
            cleaning <- true
            writeToLog (sprintf "--- CLEANING %d SELECTED RULE PATHS ---" targets.Length)
            actionStatusTxt.Text <- "Cleaning selected items..."
            Task.Run(fun () ->
                try
                    scanEngine.CleanTargets(targets, ct)
                    scanEngine.SaveStatsToDatabase()
                    let stats = scanEngine.GetStats()
                    // Rescan here on the worker; it walks every rule path on the page
                    // again, so the groups left unticked keep showing their sizes.
                    let rescanned = if ct.IsCancellationRequested then [] else scanEngine.AnalyzeTargets(pageTargets, ct)
                    Dispatcher.UIThread.Post(fun () ->
                        let freedSize = formatBytes stats.BytesFreed
                        let unread = if stats.Errors > 0 then sprintf " %d folder(s) couldn't be read; the log names them." stats.Errors else ""
                        totalFreedTxt.Text <- sprintf "RECLAIMED: %s" freedSize
                        totalFilesTxt.Text <- sprintf "FILES PURGED: %d" stats.FilesDeleted
                        actionStatusTxt.Text <- sprintf "Cleaned %d files and reclaimed %s.%s" stats.FilesDeleted freedSize unread
                        showHistory()
                        writeToLog (sprintf "CLEAN %s. Total reclaimed: %s" (if ct.IsCancellationRequested then "STOPPED" else "COMPLETE") freedSize)
                        currentScanResults <- rescanned
                        this.PopulateTargets()
                        endCleanerWork()
                    )
                with ex ->
                    writeToLog (sprintf "PURGE ERROR: %s" ex.Message)
                    Dispatcher.UIThread.Post(fun () ->
                        actionStatusTxt.Text <- "The cleanup didn't finish. See the activity log in Command Center."
                        endCleanerWork())
            ) |> ignore

        executeBtn.Click.Add(fun _ ->
            let targets = selectedTargetsForCurrentCategory()
            let pageTargets = targetsForCurrentCategory()
            if cleanerCts.IsSome then ()
            elif targets.IsEmpty then
                actionStatusTxt.Text <- "Select at least one item to clean."
            else
                let cts = beginCleanerWork()
                let groups = targets |> List.distinctBy groupKey
                let checkFirst = groups |> List.filter (fun t -> t.CheckFirst) |> List.map (fun t -> t.Name)
                task {
                    let! approved = task {
                        try
                            let! running = Task.Run<HashSet<string>>(fun () -> CleanTargets.runningProcesses())
                            let skippedOpen =
                                groups
                                |> List.choose (fun t -> t.CloseFirst |> Option.filter (CleanTargets.isOpen running) |> Option.map (fun close -> t.Name, close.App))
                            let prompt =
                                String.concat "" [
                                    sprintf "This will permanently delete files from %d selected group(s). This cannot be undone." groups.Length
                                    if not checkFirst.IsEmpty then
                                        sprintf "\n\nCheck first: %s. Each one's note says what you'll lose, or have to download, rebuild or re-index afterwards." (String.Join(", ", checkFirst))
                                    for (name, app) in skippedOpen do
                                        sprintf "\n\n%s is open, so %s will be skipped. Close it first to include it." (CleanTargets.sentenceStart app) name ]
                            let! result = AlertDialog.ShowAsync(prompt, "Confirm Cleanup", DialogButton.YesNo, IconType.Warning)
                            return result = DialogResult.Yes
                        with ex ->
                            writeToLog (sprintf "CLEANUP ERROR: %s" ex.Message)
                            return false }
                    if approved && not windowClosed then runCleanup targets pageTargets cts.Token
                    else endCleanerWork()
                } |> ignore
        )

        this.Content <- AlertDialogHost(Content = treeMenu)

        dashItem.IsSelected <- true
        if Environment.GetCommandLineArgs() |> Array.contains "--sleep-monitor" then
            selectNav sleepItem
            // Without the page the saved settings aren't loaded; don't monitor with the defaults.
            if sleepPage.IsValueCreated then sleepController.Start() |> ignore

    /// Refreshes the open cleaner page. Does nothing on other pages: opening a cleaner page calls it.
    member private this.PopulateTargets() = if currentCategory.IsSome then this.ShowTargets()

    member private this.ShowTargets() =
        let targets = targetsForCurrentCategory()

        // Privacy data (cookies, history, app state DBs) signs users out, and "Check first"
        // groups cost a long re-download, a rebuild or recovery data, so both are opt-in only.
        let fresh = targets |> List.filter (fun target -> not (preselected.Contains target.Category))
        for target in fresh do
            preselected.Add(target.Category) |> ignore
            if CleanTargets.selectedByDefault target then
                selectedGroups.Add(groupKey target) |> ignore

        let resultLookup =
            currentScanResults
            |> List.groupBy (fun r -> groupKey r.Target)
            |> Map.ofList

        let rows =
            targets
            |> List.groupBy groupKey
            |> List.map (fun (key, items) ->
                match cleanerRows.TryGetValue key with
                | true, row -> row
                | _ ->
                    let row = CleanerRow(items.Head, items.Length, key, selectedGroups, showSelected)
                    cleanerRows[key] <- row
                    row)
            |> List.sortBy (fun row -> row.Name)
        for row in rows do row.Show(Map.tryFind row.Key resultLookup)
        // The same groups keep their cards; only what changed in them is updated.
        if rows <> shownRows then
            shownRows <- rows
            targetsList.ItemsSource <- List.toArray rows
        showSelected ()

type App() =
    inherit Application()
    override this.Initialize() =
        // FluentTheme must load first: AvaloniaEdit's Fluent theme (and its SearchPanel)
        // reads base tokens like ControlContentThemeFontSize straight from it and crashes
        // without them. SynthoraTheme loads after, so its control themes still win.
        this.Styles.Add(Avalonia.Themes.Fluent.FluentTheme())
        this.Styles.Add(SynthoraTheme())
        let editStyle = Avalonia.Markup.Xaml.Styling.StyleInclude(baseUri = null)
        editStyle.Source <- Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml")
        this.Styles.Add(editStyle)
    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as d ->
            ErrorLogging.watchWindow ()
            let window = MainWindow()
            window.Opened.Add(fun _ ->
                let prune () =
                    try
                        // Leave the disk to startup first.
                        Thread.Sleep(10000)
                        let removed, failed = AppFiles.pruneOldRuntimes()
                        if removed > 0 || failed > 0 then
                            Log.Debug("Removed {Removed} runtime folders of other builds; {Failed} were in use or could not be removed", removed, failed)
                    with ex -> Log.Warning(ex, "Could not remove runtime folders of other builds")
                Thread(prune, IsBackground = true, Priority = ThreadPriority.Lowest).Start())
            d.MainWindow <- window
        | _ -> ()

module Main =
    [<STAThread>]
    [<EntryPoint>]
    let main argv =
        try
            AppLogging.configure ()
            AppDomain.CurrentDomain.UnhandledException.Add(fun args ->
                match args.ExceptionObject with
                | :? Exception as ex -> Log.Fatal(ex, "Unhandled AppDomain exception")
                | other -> Log.Fatal("Unhandled AppDomain exception: {ExceptionObject}", other)
                Log.CloseAndFlush())
            ErrorLogging.watchTasks ()

            let exitCode =
                if argv.Length = 2 && argv[0] = "--analyze-browsers" then
                    let report = KuduBridge.analyze CancellationToken.None |> fun work -> work.GetAwaiter().GetResult()
                    File.WriteAllText(Path.GetFullPath(argv[1]), System.Text.Json.JsonSerializer.Serialize(report))
                    0
                else
                    AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(argv)
            Log.Information("Plumbyr exited with code {ExitCode}", exitCode)
            Log.CloseAndFlush()
            exitCode
        with ex ->
            Log.Fatal(ex, "Plumbyr failed during startup")
            try File.WriteAllText(Path.Combine(AppFiles.dataDirectory(), "crash_log.txt"), ex.ToString()) with _ -> ()
            Log.CloseAndFlush()
            printfn "CRASH: %s" ex.Message
            1
