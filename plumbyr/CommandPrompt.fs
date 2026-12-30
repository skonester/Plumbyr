namespace WindowsCleaner

open System
open System.Diagnostics
open System.IO
open Avalonia.Media
open Iciclecreek.Terminal

/// A short name that runs a longer Windows command at the prompt.
type PromptShortcut = { Name: string; Command: string; Description: string }

module PromptShortcuts =
    let private shortcut name command description = { Name = name; Command = command; Description = description }
    let private powershell script = "powershell -NoProfile -Command \"" + script + "\""
    let private topProcesses sortBy columns =
        powershell ("Get-Process | Sort-Object " + sortBy + " -Descending | Select-Object -First 10 -Property Id, ProcessName, " + columns + " | Format-Table -AutoSize")
    let private memory = "@{Name='RAM(MB)';Expression={'{0:N1}' -f ($_.WorkingSet64/1MB)}}"

    let all =
        [ shortcut "flushdns" "ipconfig /flushdns" "Clear the DNS cache"
          shortcut "netreset" "netsh winsock reset & netsh int ip reset" "Reset Windows networking (needs a restart)"
          shortcut "dism-health" "dism /online /cleanup-image /checkhealth" "Quick check of the Windows component store"
          shortcut "dism-scan" "dism /online /cleanup-image /scanhealth" "Full check of the Windows component store"
          shortcut "dism-clean" "dism /online /cleanup-image /startcomponentcleanup" "Remove replaced Windows updates"
          shortcut "trim" "defrag C: /O" "Optimize drive C:"
          shortcut "disk-health" (powershell "Get-PhysicalDisk | Format-Table -AutoSize FriendlyName, MediaType, HealthStatus, OperationalStatus, @{Name='Size(GB)';Expression={'{0:N1}' -f ($_.Size/1GB)}}") "Show the health of each drive"
          shortcut "top-cpu" (topProcesses "CPU" ("@{Name='CPU(s)';Expression={'{0:N2}' -f $_.CPU}}, " + memory)) "Show the 10 processes that used the most CPU time"
          shortcut "top-ram" (topProcesses "WorkingSet64" memory) "Show the 10 processes using the most memory"
          shortcut "battery" "powercfg /batteryreport /output \"%USERPROFILE%\\battery_report.html\"" "Save a battery report in your user folder"
          shortcut "hibernation-off" "powercfg /hibernate off" "Turn hibernation off and delete its file"
          shortcut "hibernation-on" "powercfg /hibernate on" "Turn hibernation on"
          shortcut "reboot-bios" "shutdown /r /fw /t 5" "Restart into the UEFI/BIOS settings" ]

    /// What cmd.exe runs as it starts: Windows' own DOSKEY defines the shortcuts, then VER prints
    /// the version. They go on the command line because this prompt is elevated, so it mustn't
    /// read commands from a file that a program without administrator rights could change.
    let startup =
        // In a DOSKEY macro $T separates commands and $* is what follows the name; $_ stays as it is.
        let define (item: PromptShortcut) = "doskey " + item.Name + "=" + item.Command.Replace(" & ", " $T ")
        String.Join(" & ", (all |> List.map define) @ [ "doskey ps=powershell -NoProfile -Command $*"; "ver" ])

/// The Windows Command Prompt: a real cmd.exe in Iciclecreek.Avalonia.Terminal, with Plumbyr's
/// rights. It starts when first shown and keeps running while other pages are open.
type CommandPrompt() =
    let system = Environment.GetFolderPath(Environment.SpecialFolder.System)
    let terminal =
        new TerminalControl(
            Process = Path.Combine(system, "cmd.exe"), ProcessArgs = [| "/k"; PromptShortcuts.startup |],
            // cmd.exe reads its own command line, so it must arrive as written.
            VerbatimCommandLine = true,
            // Where an administrator's prompt opens. A user's folder could hold a planted program.
            StartingDirectory = system, BufferSize = 9000,
            Background = PageKit.consoleBackground (), Foreground = PageKit.consoleText (), CursorColor = Colors.LimeGreen,
            FontFamily = FontFamily("Consolas"), FontSize = 14.0,
            // Ctrl+V pastes, as in the Windows prompt.
            ShortcutMode = ShortcutMode.Desktop)
    let sinceStart = Stopwatch.StartNew()
    let mutable stopped = false
    let mutable disposed = false

    let start () =
        stopped <- false
        sinceStart.Restart()
        terminal.LaunchProcess() |> ignore

    do
        // The terminal ends its shell when it leaves the screen, which changing pages does. This is
        // its documented way to prevent that; Dispose ends the shell instead.
        terminal.TemplateApplied.Add(fun _ -> terminal.BeginReparent())
        terminal.ProcessExited.Add(fun _ ->
            stopped <- true
            // "exit" gives a fresh prompt. One that ends at once would only do so again.
            if not disposed && sinceStart.ElapsedMilliseconds > 2000L then start ())

    member _.Control = terminal
    member _.Focus() = terminal.Focus() |> ignore
    /// Types a command and presses Enter.
    member _.Run(command: string) =
        if stopped then start ()
        else terminal.SendInputAsync(command + "\r") |> ignore
        terminal.Focus() |> ignore

    interface IDisposable with
        member _.Dispose() =
            disposed <- true
            terminal.Dispose()
