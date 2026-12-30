namespace WindowsCleaner

open System
open System.Collections.Concurrent
open System.Text
open System.Threading
open System.Threading.Tasks
open Avalonia.Threading

/// Collects log lines from any thread and shows them on the UI thread in batches, at most about
/// 20 times a second, so a command that prints thousands of lines can't freeze the window.
type LogFeed(show: string -> unit) =
    let lines = ConcurrentQueue<string>()
    let mutable scheduled = 0

    let rec schedule () =
        if Interlocked.CompareExchange(&scheduled, 1, 0) = 0 then
            Task.Delay(50).ContinueWith(fun (_: Task) -> Dispatcher.UIThread.Post(fun () -> flush 5000)) |> ignore

    and flush limit =
        // Cleared before reading, so a line added from here on schedules its own batch.
        Interlocked.Exchange(&scheduled, 0) |> ignore
        let batch = StringBuilder()
        let mutable count = 0
        let mutable line = ""
        while count < limit && lines.TryDequeue(&line) do
            batch.Append(line).Append('\n') |> ignore
            count <- count + 1
        if count > 0 then (try show (batch.ToString()) with _ -> ())
        if not lines.IsEmpty then schedule ()

    member _.Add(message: string) =
        lines.Enqueue("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message)
        schedule ()

    /// Shows everything collected so far. UI thread only.
    member _.Flush() = flush Int32.MaxValue

    /// Drops the lines not shown yet.
    member _.Clear() = lines.Clear()
