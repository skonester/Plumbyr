# Plumbyr maintenance list

What has been fixed, what is still open, and the rules any change must keep. How the app works is in [architecture.md](architecture.md); this file doesn't repeat it.

**Status (2026-12-29):** version 1.1.0 is built and passes its automated checks. It is waiting for the owner's hands-on testing, and nothing from it is committed yet.

## How to use this file

- Every item has an ID that never changes. Use it in commits and conversations ("P3-5b").
- Items name a file and a function, not a line number, because line numbers go stale. Confirm an open item in the code before fixing it.
- When an item is finished and its tests pass, move it to **Done** as one line that says what changed.
- Add new findings to **Open** with the next free letter or number, as: what goes wrong, where, and the fix.
- Fix what the item says. Anything else you notice becomes a new item.

## Rules every change must keep

- **Look:** near-black pages (`#080808`), cards (`#121212`), and a green Consolas terminal. Colors, button styles, banners, tags and empty messages come from `PageKit`.
- **Theme order:** `FluentTheme` loads before `SynthoraTheme`, because AvaloniaEdit reads Fluent's tokens.
- **Publishing:** `PublishTrimmed=false`, `PublishReadyToRunComposite=false`, and `BuildInParallel=false`. The first two avoid broken bindings and a 22 MB larger EXE; the last avoids a locked `Plumbyr.dll` on repeat publishes.
- **One file:** `Plumbyr.exe` runs with nothing beside it.
- **Test seams stay:** `DriverScanBackend`, `DriverInstallBackend`, `DiskCleanupBackend`, `VirtualDiskBackend`, `AppsBackend`, `StartupBackend`, `ISleepPlatform`, and `RecoveryService(?workerPath)`.
- **Safe defaults:** privacy data and "Check first" groups are never preselected, and event logs on the protected list are never deleted.
- **Bundled code:** leave `Kudu/vendor` unmodified; adapt it in `Kudu/worker.mjs`.

- **Windows Settings:** open the page with its `ms-settings:` address. Don't write out a path to it; Windows renames these pages.
- **Command Prompt:** don't read commands or shortcuts from a file that a program without administrator rights could change.

## Before pushing 1.1.0

Automated checks can't cover these, because they need administrator rights or change the PC.

- [ ] Open the real `dist/win-x64/Plumbyr.exe` and visit every page.
- [ ] In Command Center, type a few commands, stop one with Ctrl+C, and copy and paste.
- [ ] Analyze and clean on Browser Cleanup. It now includes every browser profile and Opera, preselected.
- [ ] Export the logs and the driver list; check that the pop-up message looks right.
- [ ] Right-click a row in Startup and choose **Show in File Explorer**.
- [ ] Back up drivers, including to the root of a drive such as `D:\`.
- [ ] Create a restore point, and run one Optimize tweak with it.
- [ ] Install a driver update, if one is offered.
- [ ] Start sleep monitoring at sign-in and sign in again (`--sleep-monitor`).
- [ ] Leave the app open for 15 seconds, then confirm that `%LOCALAPPDATA%\Plumbyr\runtime` no longer holds folders of old builds.
- [ ] Commit the new `plumbyr/LogFeed.fs` and `plumbyr/NodeRuntime/` with the rest; the build needs both.

## Open

Suggested order: P3-5, P3-8 and P3-7, then the rest.

### P3-4 Recovered files
- [ ] **a.** `RecoveryView` uses a file's index as its position in `files` (`applyEvent`, `clearSelection`). Look files up by index instead, so a gap in the numbering can't hit the wrong file.
- [ ] **b.** `applyEvent` should reset `unreadable` when the worker stops.
- [ ] **c.** Sorted results are skipped through from the start for every page (`render`), which is slow on late pages of very large results. Keep a sorted list and rebuild it only when needed.
- [ ] **d.** `RecoveryService`: if killing a worker after a bad response fails, it stays the current worker until it exits.

### P3-5 Drivers
- [ ] **a.** `DriversView` wraps the backup, folder install and CSV handlers in a needless `Dispatcher.UIThread.InvokeAsync`.
- [ ] **b.** The same handlers read `Path.LocalPath`, which can fail for a location that isn't a local folder. Use `TryGetLocalPath()` as Space map does.
- [ ] **c.** `DriverInstaller` never removes old folders under `driver-installs`. Keep the last 20 or 90 days.
- [ ] **d.** `DriverInstaller` waits for its worker without a limit, so a child process holding the output open can hang it.
- [ ] **e.** `DriverScan.ps1` (`Read-Inventory`) fails on a device without an ID. Skip the state lookup for it.

### P3-6 Sleep diagnostics script (`Goodnight/SleepDebug.ps1`)
- [ ] **a.** Critical events are limited to 20 before they are filtered, so unrelated errors can hide the power and display ones. Filter first.
- [ ] **b.** Reading an event with an empty message fails. Check for null and split with `-split "\r?\n"`.
- [ ] **c.** The adapter lookup doesn't escape wildcards in the device ID.
- [ ] **d.** Much native output (`powercfg`, tables) reaches only the console, not the report file.
- [ ] **e.** `powercfg` and WMI are queried several times for the same data, and event queries read a whole week unfiltered. Query once and filter in the query.
- [ ] **f.** The report file is reopened for every line.
- [ ] **g.** Sections 8b and 16 each appear twice.
- [ ] **h.** Memory type reads 0 on DDR4 and DDR5; use `SMBIOSMemoryType`. The Fast Startup advice (`powercfg /h off`) also turns off hibernation; suggest `HiberbootEnabled=0`.

### P3-7 Sleep
- [ ] **a.** `SleepController` (`SleepService.fs`) keeps finished `returnToSleep` and `lidTimer` timers. Clear each one when it ends, only if it is still the current one.
- [ ] **b.** `SleepView` saves settings on the UI thread at every click of the lid delay. Wait briefly, then save in the background.
- [ ] **c.** `SleepView.Dispose` still writes to the log while the window is closing.

### P3-8 Startup, Installed apps, WSL & Docker, Windows leftovers
- [ ] **a.** After each awaited scan, stop if the page was closed before updating it.
- [ ] **b.** `InstalledAppsView` counts an open confirmation as a removal in progress, so closing the window waits for it. Track confirming separately.
- [ ] **c.** `AppRow` reads the clock for every row and sort. Use one time per scan.
- [ ] **d.** `StartupView`: a switch still being applied can collide with a new scan that replaces the rows.

### P3-9 Tidy engine (`plumbyr/Tidy`)
- [ ] **a.** `Vhdx`: a damaged disk header can divide by zero (`chunkRatio`), ask for a huge table (`batBytes`) or overflow the size. Reject such headers.
- [ ] **b.** `Vhdx.ChecksumMatches` copies up to 64 KB only to blank four bytes.
- [ ] **c.** `StartupCost.Memory` falls back to the wrong structure and works only because the layouts match.
- [ ] **d.** `StartupCost.Open` holds every process in the session open for 5 seconds. Keep only those that belong to a startup item.
- [ ] **e.** `StartupCost` and `RunningApps` don't dispose `Process.GetCurrentProcess()`.
- [ ] **f.** `LogonTasks.Run` has no time limit, and both it and `Wsl.Run` can wait forever for output a child process holds open.
- [ ] **g.** `AppScanner.IsSharedFolder` looks up the same five folders on every call.
- [ ] **h.** `VirtualDiskCompactor` needs `docker` on `PATH`. Fall back to Docker Desktop's own folder.

### P3-10 Optimize (`OptimizeService.fs`)
- [ ] **a.** `optDebloatApps` hides failures and reports success even if nothing was removed. Count what was removed and what failed.
- [ ] **b.** `run` can wait forever for output after the command exits, and keeps unlimited output.
- [ ] **c.** The power plan ID pattern in `optPower` is too loose.
- [ ] **d.** Say in the startup delay and visual effects notes that they need a new sign-in.

### P3-11 Command Center and errors (`Program.fs`)
- [ ] **c.** `PageKit.reveal` quotes its own argument, which breaks for a drive root such as `C:\`.

### Ideas, not faults
- [ ] **I-1.** Group the 18 sidebar pages under headings such as Cleanup, System and Recovery. Ask the owner first: it changes how people get around.
- [ ] **I-2.** Show friendly browser names on Browser Cleanup ("Chrome", "Opera GX"), not the rule keys ("chrome", "operaGX").

## Done in 1.1.0

### P0 Safety
- [x] **P0-1** Protected event logs are kept; risky system groups are "Check first"; fixed drive letters and duplicate rules corrected.
- [x] **P0-2** Driver backup works to a drive root, can be cancelled, and passes its arguments safely.
- [x] **P0-3** Resuming apps after sleep uses the kept process handle, so a reused process ID can't be hit.
- [x] **P0-4** Sleep recovery continues past a process or device that fails.
- [x] **P0-5** Optimize runs one task at a time, closes safely, and is honest about restore points.
- [x] **P0-6** An unreadable folder no longer hides the rest of its group.
- [x] **P0-7** One cleanup at a time; an empty selection stays empty; Browser Cleanup has its own sidebar page.

### P1 Speed and size
- [x] **P1-1** Bundled files unpack when first needed, and folders of old builds are removed.
- [x] **P1-2** The Dashboard reads its system summary once, without slow WMI queries.
- [x] **P1-3** Pages are built when first opened.
- [x] **P1-4** The icon is 256×256 (61 KB, was 1.7 MB).
- [x] **P1-5** Recovery and Sleep no longer run timers while idle.
- [x] **P1-6** FSharp.Json and an unused reference removed; ReadyToRun build. The window opened in about 0.9 s, down from 1.7 s.
- [x] **P1-7** Faster scans, and logs that stay responsive under heavy output.

### P2 Interface
- [x] **P2-1** The Dashboard shows real cleanup totals and memory and drive use; white header strip fixed.
- [x] **P2-2** Tags, switches, warning banners, empty-page messages, calmer buttons, page numbers, export pop-ups, and a terminal-style Drivers log.
- [x] **P2-3** One set of colors, a minimum window size, right-click path menus, cleaner cards that update in place, and **Refresh drives** on Space map. App icon lookups were turned off, because no page shows icons.

### P3 Correctness
- [x] **P3-1** Browser rules cover every profile and both Opera layouts, on Browser Cleanup and the Browsers page.
- [x] **P3-2** Removed `FileOperations.fs` and `ActivityLog.fs`, which nothing used.
- [x] **P3-3** Cleanup history is only ever added to, skips damaged lines, and is safe with two Plumbyrs open.
- [x] **P3-11a** Uncaught errors in background tasks and in the window are logged.
- [x] **P3-11b** Command Center is a real Command Prompt (Iciclecreek.Avalonia.Terminal), so Ctrl+C stops a command. Plumbyr's messages have their own **Activity log** tab.
- [x] **P3-13** Installed apps mentions the launch history only with the filter that needs it, and opens the Windows setting itself.
- [x] **P3-12** The release workflow runs every check in the list below.

## Checks

Run the ones a change affects, and all of them before a release. From the repository root:

```powershell
dotnet run --project tests/CleanupRulesSmoke/CleanupRulesSmoke.fsproj -c Release
dotnet run --project tests/TidyPagesSmoke/TidyPagesSmoke.fsproj -c Release
dotnet run --project tests/DriverSmoke/DriverSmoke.fsproj -c Release
dotnet run --project tests/SleepSmoke/SleepSmoke.fsproj -c Release
dotnet run --project tests/RecoverySmoke/RecoverySmoke.fsproj -c Release
dotnet run --project tests/SpaceMapUiSmoke/SpaceMapUiSmoke.fsproj -c Release
dotnet run --project tests/TidyCore/Tidy.Core.Tests.csproj -c Release
cargo test --locked --manifest-path plumbyr/Reclaim/Cargo.toml --target-dir .build/recovery
./tests/GoodnightScriptsSmoke.ps1
./scripts/Publish.ps1
dotnet fsi tests/SpaceScannerSmoke.fsx
dotnet fsi tests/KuduBridgeSmoke.fsx
./tests/SingleFileSmoke.ps1    # as administrator
```

The page tests save pictures to `.build/`. Look at them after any change to a page.
