namespace WindowsCleaner

open System
open System.ComponentModel
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Templates
open Avalonia.Data
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Styling
open Avalonia.Threading
open ByteSizeLib
open Synthora.Controls
open Synthora.Overlays

/// A DataGrid row that tells its cells when a value changes.
type ObservableRow() =
    let changed = Event<PropertyChangedEventHandler, PropertyChangedEventArgs>()
    member this.Notify([<ParamArray>] names: string array) =
        for name in names do changed.Trigger(this, PropertyChangedEventArgs(name))
    interface INotifyPropertyChanged with
        [<CLIEvent>] member _.PropertyChanged = changed.Publish

/// The status strip shared by the pages built on Tidy's engine: a progress bar over one line of text.
type PageStatus(initial: string) =
    let text = TextBlock(Text = initial, FontSize = 13.0, TextWrapping = TextWrapping.Wrap)
    let progress = ProgressBar(Minimum = 0.0, Maximum = 100.0, Height = 6.0, IsIndeterminate = true, IsVisible = false)
    let panel = StackPanel(Spacing = 6.0)
    do panel.Children.AddRange [progress :> Control; text]
    member _.Control = panel :> Control
    member _.Text
        with get () = text.Text
        and set (value: string) = text.Text <- value
    member _.Busy
        with get () = progress.IsVisible
        and set (value: bool) = progress.IsVisible <- value

/// The questions a page asks before changing anything, and how it reports the outcome; tests answer them.
type PageDialogs =
    { Confirm: string -> string -> Task<bool>
      Inform: string -> string -> IconType -> Task<unit> }

/// Building blocks for the Startup, Installed apps, WSL & Docker and Windows leftovers pages.
/// Theme resources are looked up when a page is built, never at module start, because
/// Application.Current does not exist until Avalonia is running.
module PageKit =
    let brush (key: string) = Application.Current.FindResource(key) :?> IBrush

    /// Plumbyr's card background, matching the other pages.
    let cardBackground () = SolidColorBrush.Parse("#121212") :> IBrush

    let formatBytes (bytes: int64) = ByteSize.FromBytes(float (max 0L bytes)).ToString()

    /// "today", "3 days ago", "5 months ago", "2 years ago".
    let age (utc: DateTime) (nowUtc: DateTime) =
        let days = (nowUtc - utc).TotalDays
        if days < 1.0 then "today"
        elif days < 2.0 then "yesterday"
        elif days < 31.0 then sprintf "%d days ago" (int days)
        elif days < 365.0 then
            let months = max 1 (int (days / 30.44))
            if months = 1 then "1 month ago" else sprintf "%d months ago" months
        else
            let years = max 1 (int (days / 365.25))
            if years = 1 then "1 year ago" else sprintf "%d years ago" years

    let localDate (utc: Nullable<DateTime>) =
        if utc.HasValue then utc.Value.ToLocalTime().ToString("d") else "—"

    let plural (count: int) (one: string) (many: string) =
        sprintf "%d %s" count (if count = 1 then one else many)

    /// Runs blocking work on the thread pool. Awaiting it from the UI thread resumes there.
    let background (work: unit -> 'T) : Task<'T> = Task.Run<'T>(Func<'T>(work))

    /// Runs work that is itself asynchronous on the thread pool, so none of it runs on the UI thread.
    let backgroundTask (work: unit -> Task<'T>) : Task<'T> = Task.Run<'T>(Func<Task<'T>>(work))

    let onUi (action: unit -> unit) =
        if Dispatcher.UIThread.CheckAccess() then action() else Dispatcher.UIThread.Post(action)

    let actionButton (text: string) (variant: string) =
        let button =
            Button(Content = text, Height = 38.0, Padding = Thickness(16.0, 0.0),
                   FontWeight = FontWeight.SemiBold, Margin = Thickness(0.0, 0.0, 8.0, 8.0),
                   Theme = (Application.Current.FindResource("SolidButtonTheme") :?> ControlTheme))
        if variant <> "" then button.Classes.Add(variant)
        button

    let heading (title: string) (subtitle: string) =
        let panel = StackPanel(Spacing = 4.0, Margin = Thickness(0.0, 0.0, 0.0, 16.0))
        panel.Children.Add(TextBlock(Text = title, FontSize = 32.0, FontWeight = FontWeight.Black))
        panel.Children.Add(TextBlock(Text = subtitle, FontSize = 14.0, Foreground = brush "ThemeForegroundLowBrush", TextWrapping = TextWrapping.Wrap))
        panel

    let card (child: Control) =
        Border(Background = cardBackground(), CornerRadius = CornerRadius(8.0),
               Padding = Thickness(16.0, 10.0), Margin = Thickness(0.0, 0.0, 0.0, 8.0), Child = child)

    let toolbar (controls: Control list) =
        let panel = WrapPanel(Orientation = Orientation.Horizontal, Margin = Thickness(0.0, 0.0, 0.0, 4.0))
        for control in controls do panel.Children.Add(control)
        panel

    let searchBox (placeholder: string) =
        TextBox(PlaceholderText = placeholder, Height = 38.0, MinWidth = 240.0,
                Padding = Thickness(8.0, 0.0), Margin = Thickness(0.0, 0.0, 8.0, 8.0),
                VerticalContentAlignment = VerticalAlignment.Center)

    let choice (options: string array) =
        ComboBox(ItemsSource = options, SelectedIndex = 0, MinWidth = 150.0, Height = 38.0,
                 Margin = Thickness(0.0, 0.0, 8.0, 8.0), VerticalContentAlignment = VerticalAlignment.Center)

    let label () =
        TextBlock(FontSize = 12.0, Foreground = brush "ThemeForegroundLowBrush",
                  VerticalAlignment = VerticalAlignment.Center, Margin = Thickness(4.0, 0.0, 8.0, 8.0),
                  TextWrapping = TextWrapping.Wrap)

    let grid () =
        DataGrid(AutoGenerateColumns = false, IsReadOnly = false, CanUserResizeColumns = true,
                 CanUserSortColumns = true, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                 BorderThickness = Thickness(0.0))

    /// A read-only text column; <paramref name="sortBy"/> names the property it sorts by, or "" for its text.
    let textColumn (header: string) (path: string) (width: float) (sortBy: string) =
        let column = DataGridTextColumn(Header = header, IsReadOnly = true, Binding = Binding(path), Width = DataGridLength(width))
        if sortBy <> "" then column.SortMemberPath <- sortBy
        column :> DataGridColumn

    /// A column that wraps its text. Columns keep fixed widths and the list scrolls sideways:
    /// a star-sized column would make the grid squeeze the others to slivers.
    let wrapColumn (header: string) (path: string) (width: float) =
        let template = FuncDataTemplate<obj>((fun _ _ ->
            let text = TextBlock(TextWrapping = TextWrapping.Wrap, FontSize = 12.0, Margin = Thickness(6.0, 4.0),
                                 VerticalAlignment = VerticalAlignment.Center)
            text.Bind(TextBlock.TextProperty, Binding(path)) |> ignore
            text :> Control), true)
        DataGridTemplateColumn(Header = header, CellTemplate = template, SortMemberPath = path, Width = DataGridLength(width)) :> DataGridColumn

    /// A checkbox bound two-way to <paramref name="path"/> and enabled by <paramref name="enabledPath"/>.
    let checkColumn (header: string) (path: string) (enabledPath: string) =
        let template = FuncDataTemplate<obj>((fun _ _ ->
            let box = CheckBox(HorizontalAlignment = HorizontalAlignment.Center)
            box.Bind(CheckBox.IsCheckedProperty, Binding(path, Mode = BindingMode.TwoWay)) |> ignore
            box.Bind(CheckBox.IsEnabledProperty, Binding(enabledPath)) |> ignore
            box :> Control), true)
        DataGridTemplateColumn(Header = header, CellTemplate = template, SortMemberPath = path,
                               Width = DataGridLength(max 64.0 (float header.Length * 9.0 + 26.0))) :> DataGridColumn

    /// The page layout: heading, toolbar rows, the status strip, then the list filling the rest.
    let layout (top: Control list) (status: PageStatus) (body: Control) =
        let rows = (List.replicate (top.Length + 1) "Auto") @ ["*"] |> String.concat ","
        let root = Grid(RowDefinitions = RowDefinitions(rows), Margin = Thickness(30.0))
        top |> List.iteri (fun index control -> Grid.SetRow(control, index); root.Children.Add(control))
        let strip = card status.Control
        Grid.SetRow(strip, top.Length)
        root.Children.Add(strip)
        Grid.SetRow(body, top.Length + 1)
        root.Children.Add(body)
        root

    let confirm (message: string) (title: string) = task {
        let! result = AlertDialog.ShowAsync(message, title, DialogButton.YesNo, IconType.Warning)
        return result = DialogResult.Yes }

    let inform (message: string) (title: string) (icon: IconType) = task {
        let! _ = AlertDialog.ShowAsync(message, title, DialogButton.OK, icon)
        return () }

    /// Synthora's dialogs, shown over Plumbyr's window.
    let dialogs = { Confirm = confirm; Inform = inform }

    /// The first <paramref name="count"/> names as bullet lines, with an ellipsis if there were more.
    let bullets (count: int) (names: string list) =
        let shown = names |> List.truncate count |> List.map (fun name -> "• " + name) |> String.concat "\n"
        if names.Length > count then shown + sprintf "\n… and %d more" (names.Length - count) else shown
