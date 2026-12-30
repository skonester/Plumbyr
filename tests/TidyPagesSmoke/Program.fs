// Drives the Startup, Installed apps, WSL & Docker and Windows leftovers pages headless,
// with stand-in backends: nothing here reads or changes the real startup entries, apps,
// virtual disks or Disk Cleanup handlers.
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Headless
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.VisualTree
open Avalonia.Interactivity
open Avalonia.LogicalTree
open Avalonia.Media
open Avalonia.Media.Imaging
open Avalonia.Threading
open Synthora.Controls
open Tidy.Core.Apps
open Tidy.Core.Catalog
open Tidy.Core.Deletion
open Tidy.Core.Startup
open Tidy.Core.VirtualDisks
open WindowsCleaner

let check condition message = if not condition then failwith message
let descendants<'T when 'T :> Control> (root: Control) = root.GetLogicalDescendants() |> Seq.choose (function :? 'T as item -> Some item | _ -> None)
let buttonStarting (prefix: string) root =
    descendants<Button> root |> Seq.find (fun item -> item.Content :? string && (string item.Content).StartsWith(prefix, StringComparison.Ordinal))
let click (button: Button) =
    check button.IsEnabled (sprintf "Button '%O' is disabled" button.Content)
    button.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
let waitUntil label predicate =
    let timer = Stopwatch.StartNew()
    while not (predicate()) && timer.Elapsed < TimeSpan.FromSeconds(20.0) do
        Dispatcher.UIThread.RunJobs()
        Thread.Sleep(5)
    Dispatcher.UIThread.RunJobs()
    check (predicate()) ("Timed out: " + label)
let rowsOf<'T> (root: Control) =
    let grid = descendants<DataGrid> root |> Seq.exactlyOne
    match grid.ItemsSource with
    | :? ('T array) as rows -> rows
    | _ -> [||]
let saw (messages: ResizeArray<string>) (text: string) = messages |> Seq.exists (fun m -> m.Contains(text, StringComparison.Ordinal))
let noErrors (messages: ResizeArray<string>) page =
    let errors = messages |> Seq.filter (fun m -> m.Contains("[ERROR]", StringComparison.Ordinal)) |> Seq.toList
    check errors.IsEmpty (sprintf "%s reported errors: %A" page errors)

let show (content: Control) =
    let window = Window(Width = 1280.0, Height = 820.0, Content = content,
                        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
                        Background = SolidColorBrush.Parse("#080808"))
    window.Show()
    Dispatcher.UIThread.RunJobs()
    window

let capture (window: Window) (name: string) =
    let path = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../.build", name))
    Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore
    Dispatcher.UIThread.RunJobs()
    use frame = window.CaptureRenderedFrame()
    check (not (isNull frame)) "Page did not render"
    frame.Save(path, PngBitmapEncoderOptions.Default)
    printfn "Rendered page: %s" path

/// Records every question a page asks and answers yes.
type Dialogs() =
    member val Asked = ResizeArray<string * string>()
    member val Told = ResizeArray<string * string>()
    member this.Value =
        { Confirm = fun message title -> this.Asked.Add((title, message)); Task.FromResult true
          Inform = fun message title _ -> this.Told.Add((title, message)); Task.FromResult () }

let startupPage () =
    let messages = ResizeArray<string>()
    let steamPath = @"C:\Apps\Steam\steam.exe"
    let steam = StartupItem(Id = "run:HKCU:Steam", Source = StartupSource.Registry, Name = "Steam", Publisher = "Valve",
                            Command = "\"" + steamPath + "\" -silent", ProgramPath = steamPath, IsEnabled = true)
    let helper = StartupItem(Id = "folder:user:Helper.lnk", Source = StartupSource.StartupFolder, Name = "Helper",
                             Command = @"C:\Apps\Helper.lnk", IsEnabled = false, AddedUtc = Nullable(DateTime.UtcNow.AddDays(-40.0)))
    let locked = StartupItem(Id = @"task:\Vendor\Updater", Source = StartupSource.ScheduledTask, Name = "Vendor updater",
                             Command = @"C:\Apps\update.exe", IsEnabled = true, ForEveryone = true)
    let switched = ResizeArray<string * bool>()
    let backend =
        { Scan = fun _ -> [steam; helper; locked]
          Measure = fun _ _ -> Task.FromResult(Dictionary<string, RunningCost>(dict [steam.Id, RunningCost(2, 150L * 1024L * 1024L, 0.012)]))
          Switch = fun item enable ->
            switched.Add((item.Id, enable))
            if item.Id = locked.Id then Some "Windows didn't allow the change." else None
          SignIn = fun () -> [SignInProcess(steamPath, 1500L, 4L * 1024L * 1024L)] }
    use view = new StartupView(messages.Add, backend)
    let window = show view
    let empty () = descendants<Synthora.Controls.EmptyBox> view |> Seq.exactlyOne
    check ((empty()).IsVisible && (empty()).Text.Contains "Select Scan") "The unscanned page doesn't say what to do"
    capture window "tidy-startup-empty.png"
    view.ScanIfNeeded()
    waitUntil "startup scan and measurement" (fun () -> saw messages "Startup scan complete")
    let rows = rowsOf<StartupRow> view
    check (rows.Length = 3) "Startup rows are missing"
    check (not (empty()).IsVisible) "The empty message covers the list"
    check (rows[0].Name = "Steam" && rows[0].Memory <> "" && rows[0].Cpu = "1.2%") "Rows aren't sorted by measured memory"
    check ((rows |> Array.find (fun r -> r.Name = "Helper")).Memory = "Not running") "An unmeasured row should say it isn't running"
    let steamRow = rows |> Array.find (fun r -> r.Name = "Steam")
    // Right-clicking a row offers its program's path.
    let copied =
        let cell = window.GetVisualDescendants() |> Seq.pick (function :? DataGridRow as row when obj.ReferenceEquals(row.DataContext, steamRow) -> Some row | _ -> None)
        let opened = ResizeArray<MenuItem>()
        use watching =
            Avalonia.Controls.Primitives.Popup.IsOpenProperty.Changed.Subscribe(fun change ->
                match change.Sender with
                | :? Avalonia.Controls.Primitives.Popup as popup when popup.IsOpen ->
                    match popup.Child with
                    | :? MenuFlyoutPresenter as presenter -> opened.AddRange(presenter.Items |> Seq.cast<MenuItem>)
                    | _ -> ()
                | _ -> ())
        cell.RaiseEvent(ContextRequestedEventArgs())
        waitUntil "path menu" (fun () -> opened.Count = 2)
        opened[0].RaiseEvent(RoutedEventArgs(MenuItem.ClickEvent))
        Dispatcher.UIThread.RunJobs()
        window.Clipboard.TryGetTextAsync().GetAwaiter().GetResult()
    check (copied = steam.ProgramPath) "Copy path didn't copy the program's path"
    steamRow.Enabled <- false
    waitUntil "switch off" (fun () -> saw messages "Turned off Steam")
    check (not steamRow.Enabled && steamRow.CanSwitch && switched.Contains((steam.Id, false))) "Steam wasn't switched off"
    let lockedRow = rows |> Array.find (fun r -> r.Name = "Vendor updater")
    lockedRow.Enabled <- false
    waitUntil "refused switch" (fun () -> saw messages "Vendor updater wasn't turned off")
    check (lockedRow.Enabled && lockedRow.CanSwitch) "A refused switch should spring back"
    click (buttonStarting "Check sign-in" view)
    waitUntil "sign-in records" (fun () -> saw messages "Sign-in records read")
    check (steamRow.AtSignIn.StartsWith("1.5 s CPU", StringComparison.Ordinal)) "Sign-in cost wasn't matched to its program"
    let filter = descendants<ComboBox> view |> Seq.find (fun c -> c.ItemCount = 3)
    filter.SelectedIndex <- 2
    Dispatcher.UIThread.RunJobs()
    check ((rowsOf<StartupRow> view).Length = 2) "The Off filter should show the two items that are off"
    filter.SelectedIndex <- 0
    capture window "tidy-startup.png"
    noErrors messages "Startup"
    window.Close()
    printfn "PASS: Startup scans, measures, switches with Windows' switch, springs back when refused and reads sign-in records."

let installedAppsPage () =
    let messages = ResizeArray<string>()
    let dialogs = Dialogs()
    let extra = PreinstalledEntry(Match = "Microsoft.MicrosoftSolitaireCollection", Name = "Solitaire", Tier = "safe",
                                  Explanation = "Card games that came with Windows. Reinstall them from the Microsoft Store.")
    let solitaire = InstalledApp(Id = "Microsoft.MicrosoftSolitaireCollection_1.0_x64__8wekyb3d8bbwe", Kind = AppKind.Store,
                                 Name = "Solitaire", Publisher = "Microsoft", SizeBytes = 120L * 1024L * 1024L, Preinstalled = extra)
    let editor = InstalledApp(Id = @"HKLM64\{EDITOR}", Kind = AppKind.Desktop, Name = "Old Editor", Publisher = "Example",
                              SizeBytes = 300L * 1024L * 1024L, LastUsedUtc = Nullable(DateTime.UtcNow.AddDays(-200.0)),
                              InstalledUtc = Nullable(DateTime.UtcNow.AddDays(-400.0)))
    let browser = InstalledApp(Id = @"HKCU\Browser", Kind = AppKind.Desktop, Name = "Browser", SizeBytes = 500L * 1024L * 1024L,
                               IsRunning = true, InstalledUtc = Nullable(DateTime.UtcNow.AddDays(-400.0)))
    let removed = ResizeArray<string>()
    let backend =
        { Scan = fun _ -> [solitaire; editor; browser], true
          OpenLaunchHistorySetting = ignore
          Remove = fun app ->
            removed.Add(app.Id)
            Task.FromResult(
                if app.Id = editor.Id then AppRemovalResult(app, false, "Still installed. If its uninstaller is still open, finish it there, then scan again.")
                else AppRemovalResult(app, true, null)) }
    use view = new InstalledAppsView(messages.Add, backend, dialogs.Value)
    let window = show view
    view.ScanIfNeeded()
    waitUntil "app scan" (fun () -> saw messages "Found 3 apps")
    let rows = rowsOf<AppRow> view
    check (rows[0].Name = "Browser" && rows[0].Usage = "Open now") "Apps aren't sorted largest first"
    check (rows |> Array.forall (fun r -> not r.Selected)) "Nothing should be selected for you"
    click (buttonStarting "Select safe extras" view)
    check ((rows |> Array.find (fun r -> r.Name = "Solitaire")).Selected) "Safe extras weren't selected"
    (rows |> Array.find (fun r -> r.Name = "Old Editor")).Selected <- true
    Dispatcher.UIThread.RunJobs()
    click (buttonStarting "Uninstall 2 apps" view)
    waitUntil "removal" (fun () -> saw messages "Uninstalled 1 app")
    let title, prompt = dialogs.Asked |> Seq.exactlyOne
    check (title = "Uninstall 2 apps?" && prompt.Contains("can't go to the Recycle Bin") && prompt.Contains("Microsoft Store") && prompt.Contains("own uninstaller")) "The removal wasn't confirmed with its consequences"
    check (List.ofSeq removed = [solitaire.Id; editor.Id]) "Apps weren't removed one at a time, in order"
    check ((rows |> Array.find (fun r -> r.Name = "Solitaire")).IsRemoved) "The removed app isn't marked"
    check ((rows |> Array.find (fun r -> r.Name = "Old Editor")).Status.StartsWith("⚠ Still installed", StringComparison.Ordinal)) "The failure isn't shown"
    waitUntil "failure summary" (fun () -> dialogs.Told.Count = 1)
    let filter = descendants<ComboBox> view |> Seq.find (fun c -> c.ItemCount = 3 && string (Seq.head (Seq.cast<obj> c.ItemsSource)) = "All apps")
    filter.SelectedIndex <- 2
    Dispatcher.UIThread.RunJobs()
    check ((rowsOf<AppRow> view |> Array.map (fun r -> r.Name)) = [| "Old Editor" |]) "Only the app not opened in 90 days should be listed; an open app never is"
    filter.SelectedIndex <- 0
    capture window "tidy-installed-apps.png"
    // A PC that keeps no launch history says so only with the filter that needs it.
    let settingOpened = ref false
    use untracked = new InstalledAppsView(messages.Add, { backend with Scan = (fun _ -> [solitaire; editor], false); OpenLaunchHistorySetting = fun () -> settingOpened.Value <- true }, dialogs.Value)
    let untrackedWindow = show untracked
    untracked.ScanIfNeeded()
    waitUntil "untracked scan" (fun () -> rowsOf<AppRow> untracked |> Array.length = 2)
    let historyButton = buttonStarting "Open the Windows setting" untracked
    check (not historyButton.IsVisible && descendants<Synthora.Controls.Banner> untracked |> Seq.isEmpty) "The launch history is mentioned before it matters"
    (descendants<ComboBox> untracked |> Seq.find (fun c -> c.ItemCount = 3 && string (Seq.head (Seq.cast<obj> c.ItemsSource)) = "All apps")).SelectedIndex <- 2
    Dispatcher.UIThread.RunJobs()
    check historyButton.IsVisible "The launch history setting isn't offered"
    click historyButton
    check settingOpened.Value "The launch history setting didn't open"
    let tips = ResizeArray<string>()
    use watching =
        Avalonia.Controls.Primitives.Popup.IsOpenProperty.Changed.Subscribe(fun change ->
            match change.Sender with
            | :? Avalonia.Controls.Primitives.Popup as popup when popup.IsOpen && not (isNull popup.Child) ->
                popup.Child.GetLogicalDescendants() |> Seq.iter (function :? TextBlock as text -> tips.Add text.Text | _ -> ())
            | _ -> ())
    PageKit.tip untracked "Export finished"
    waitUntil "pop-up message" (fun () -> tips.Contains "Export finished")
    capture untrackedWindow "tidy-apps-untracked.png"
    untrackedWindow.Close()
    noErrors messages "Installed apps"
    window.Close()
    printfn "PASS: Installed apps selects nothing for you, confirms, removes one at a time, reports failures and filters unused apps."

let virtualDisksPage () =
    let messages = ResizeArray<string>()
    let dialogs = Dialogs()
    let gb = 1024L * 1024L * 1024L
    let ubuntuPath = @"C:\Users\me\AppData\Local\wsl\{1234}\ext4.vhdx"
    let dockerPath = @"C:\Users\me\AppData\Local\Docker\wsl\disk\docker_data.vhdx"
    let mutable compacted = false
    let disks () =
        [ VirtualDisk("Ubuntu", ubuntuPath, VirtualDiskOwner.Wsl, VhdxUsage((if compacted then 4L else 10L) * gb, 4L * gb))
          VirtualDisk("Docker Desktop data", dockerPath, VirtualDiskOwner.Docker, VhdxUsage(8L * gb, 8L * gb), FreesSpaceOnlyAfterTrim = true)
          VirtualDisk("Debian", @"C:\wsl\debian\ext4.vhdx", VirtualDiskOwner.Wsl, VhdxUsage(2L * gb, 2L * gb)) ]
    let asked = ResizeArray<string list>()
    let backend =
        { Scan = disks
          RunningDistros = fun () -> ["Ubuntu"]
          IsDockerRunning = fun () -> true
          Compact = fun paths progress _ -> task {
            asked.Add(paths)
            progress.Report("Shutting down WSL…")
            // Compacting takes a while; the page shows each step while it runs.
            do! Task.Delay(200)
            compacted <- true
            return CleanResult(6L * gb, [| ubuntuPath |], [| CleanFailure(dockerPath, "Plumbyr couldn't stop Docker Desktop. Quit it from its icon in the taskbar, then try again.") |]) } }
    use view = new VirtualDisksView(messages.Add, backend, dialogs.Value)
    let window = show view
    view.ScanIfNeeded()
    waitUntil "disk scan" (fun () -> saw messages "Found 3 WSL or Docker disks; 2 worth compacting")
    let rows = rowsOf<VirtualDiskRow> view
    check (rows[0].Name = "Ubuntu" && rows[0].GivesBack <> "Already compact") "Disks aren't sorted by what they give back"
    let debian = rows |> Array.find (fun r -> r.Name = "Debian")
    debian.Selected <- true
    check (not debian.Selected && debian.GivesBack = "Already compact") "A compact disk can't be selected"
    for row in rows do row.Selected <- true
    Dispatcher.UIThread.RunJobs()
    click (buttonStarting "Compact 2 disks" view)
    waitUntil "compaction" (fun () -> saw messages "Compacted 1 disk")
    let title, prompt = dialogs.Asked |> Seq.exactlyOne
    check (title = "Compact 2 disks?" && prompt.Contains("running Linux distros stop (Ubuntu)") && prompt.Contains("Docker Desktop quits") && prompt.Contains("trimmed first")) "Compaction wasn't confirmed with what stops"
    check (asked.Count = 1 && asked[0] = [ubuntuPath; dockerPath]) "The selected disks weren't compacted"
    check (saw messages "Shutting down WSL…") "Compaction progress wasn't reported"
    waitUntil "rescan after compaction" (fun () ->
        let current = rowsOf<VirtualDiskRow> view
        current.Length = 3 && (current |> Array.exists (fun r -> r.Name = "Ubuntu" && r.Status = "✔ Compacted"))
        && (current |> Array.exists (fun r -> r.Name = "Docker Desktop data" && r.Status.StartsWith("⚠ Plumbyr couldn't stop Docker Desktop", StringComparison.Ordinal))))
    capture window "tidy-wsl-docker.png"
    noErrors messages "WSL & Docker"
    window.Close()
    printfn "PASS: WSL & Docker measures disks, confirms what stops, compacts only what is worth it and keeps each result visible."

let windowsLeftoversPage () =
    let messages = ResizeArray<string>()
    let dialogs = Dialogs()
    let entry key name tier = WindowsCleanupEntry(Key = key, Name = name, Tier = tier, Explanation = name + " explanation.")
    let entries =
        [ entry "Delivery Optimization Files" "Delivery Optimization Files" "safe"
          entry "Update Cleanup" "Windows Update Cleanup" "medium"
          entry "Setup Log Files" "Setup Log Files" "safe" ]
    let apartments = ResizeArray<ApartmentState>()
    let purged = ResizeArray<string>()
    let backend =
        { Entries = entries
          Measure = fun key ->
            lock apartments (fun () -> apartments.Add(Thread.CurrentThread.GetApartmentState()))
            match key with
            | "Delivery Optimization Files" -> Some (512L * 1024L * 1024L)
            | "Update Cleanup" -> Some 0L
            | _ -> None
          Purge = fun key progress ->
            lock apartments (fun () -> apartments.Add(Thread.CurrentThread.GetApartmentState()))
            purged.Add(key)
            progress (256L * 1024L * 1024L)
            Ok (512L * 1024L * 1024L) }
    use view = new WindowsLeftoversView(messages.Add, backend, dialogs.Value)
    let window = show view
    let rows = rowsOf<CleanupRow> view
    check (rows.Length = 3 && rows |> Array.forall (fun r -> r.Size = "Not checked" && not r.CanSelect)) "Nothing can be selected before it is checked"
    click (buttonStarting "Check sizes" view)
    waitUntil "size check" (fun () -> saw messages "1 item can be cleaned")
    check (rows[0].CanSelect && rows[1].Size = "Nothing to clean" && rows[2].Size = "Not on this PC") "Sizes weren't shown"
    check (saw messages "this one can take a few minutes") "The slow Update Cleanup check wasn't flagged"
    rows[1].Selected <- true
    check (not rows[1].Selected) "An empty cleanup can't be selected"
    rows[0].Selected <- true
    Dispatcher.UIThread.RunJobs()
    click (buttonStarting "Clean 1 item" view)
    waitUntil "cleanup" (fun () -> saw messages "Windows cleanup finished")
    let title, prompt = dialogs.Asked |> Seq.exactlyOne
    check (title = "Clean 1 item for good?" && prompt.Contains("can't go to the Recycle Bin")) "The cleanup wasn't confirmed"
    check (List.ofSeq purged = ["Delivery Optimization Files"] && rows[0].Status.StartsWith("✔ Freed", StringComparison.Ordinal)) "Only the selected cleanup should run"
    check (apartments.Count = 4 && apartments |> Seq.forall (fun a -> a = ApartmentState.STA)) "Disk Cleanup handlers must run on an STA thread"
    capture window "tidy-windows-leftovers.png"
    noErrors messages "Windows leftovers"
    window.Close()
    printfn "PASS: Windows leftovers checks sizes on STA threads, offers only what has something to clean and confirms first."

[<STAThread; EntryPoint>]
let main _ =
    AppBuilder.Configure<App>().UseSkia().UseHeadless(AvaloniaHeadlessPlatformOptions(UseHeadlessDrawing = false)).SetupWithoutStarting() |> ignore
    // Awaited work resumes on the UI thread, as it does in the app.
    AvaloniaSynchronizationContext.InstallIfNeeded()
    startupPage ()
    installedAppsPage ()
    virtualDisksPage ()
    windowsLeftoversPage ()
    0
