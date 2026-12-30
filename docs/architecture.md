# Plumbyr architecture and contributor guide

Plumbyr is a Windows cleaner and diagnostics application built with F# and Avalonia. This guide covers implementation, detailed feature behavior, building, verification, and releases. See the [README](../README.md) for downloads and a user overview.

[Build and run](#build-and-run) · [Application structure](#application-structure) · [Feature behavior](#feature-behavior) · [Verification](#verification) · [Release pipeline](#release-pipeline) · [Credits](#third-party-code-and-licenses)

## Build and run

Building requires Windows x64, the .NET 10 SDK, Windows PowerShell, Rust 1.94 or later, and Visual C++ build tools. The first build restores NuGet/Cargo packages and downloads a checksum-pinned Node archive from nodejs.org. Later builds reuse the local caches. A separate Node/npm installation is unnecessary. Rust builds the bundled recovery engine; published apps require no Rust installation.

From the repository root:

```powershell
# Publish the self-contained executable to dist/win-x64/Plumbyr.exe
./scripts/Publish.ps1

# Run a development build
dotnet run --project plumbyr/Plumbyr.fsproj
```

The equivalent publish command is:

```powershell
dotnet publish plumbyr/Plumbyr.fsproj -c Release -p:PublishProfile=SingleFile -r win-x64
```

The [SingleFile publish profile](../plumbyr/Properties/PublishProfiles/SingleFile.pubxml) sets `SelfContained=true`, `PublishSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, `EnableCompressionInSingleFile=true`, `PublishReadyToRun=true`, `PublishReadyToRunComposite=false`, `PublishTrimmed=false`, and `RuntimeIdentifier=win-x64`. Trimming is disabled to preserve reflection and Avalonia bindings.

ReadyToRun precompiles the app's own libraries; .NET's are precompiled already. The composite default would recompile those too, which adds about 22 MB to the EXE without opening the window any sooner. The bundled Node runtime is in a separate assembly, [Plumbyr.Node](../plumbyr/NodeRuntime/Plumbyr.Node.csproj), because the EXE decompresses an assembly whole when it loads, and Node is needed only for browser analysis.

The publish script verifies that the output directory contains exactly one file: `Plumbyr.exe`.

The app manifest requires administrator access. Published builds include the .NET runtime, bundled Node, cleanup rules, and helper scripts. See Microsoft's [single-file deployment documentation](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview) for the underlying bundling mechanism.

## Application structure

The desktop shell uses Avalonia with Synthora controls. The project targets `net10.0-windows10.0.26100.0`, with Windows 10 version 2004 (build 19041) as its minimum supported version; the Windows SDK target supplies the WinRT package manager that removes Store apps. It references the C# `Tidy.Core` library in [plumbyr/Tidy](../plumbyr/Tidy/README.md), and its package references include Avalonia 12.1.4, Synthora, AvaloniaEdit, Iciclecreek.Avalonia.Terminal, Serilog, ByteSize, System.Management, System.Diagnostics.EventLog, and Vortice.DXGI. Exact dependency versions live in [Plumbyr.fsproj](../plumbyr/Plumbyr.fsproj).

| Component | Responsibility |
| --- | --- |
| `Program.fs` | Application startup, navigation, dashboard, cleanup controls, Command Center, and window lifecycle. |
| `AppFiles` | Unpack and verify embedded payloads on first use; remove those of other builds; resolve application data and runtime paths. |
| `RuleLoader`, `CleanTargets`, `ScanEngine` | Turn JSON rules into cleanup targets, analyze paths, execute selected cleanup, and collect results. |
| `KuduBridge`, `BrowserAnalysisView` | Run the bundled Node worker and display Chromium cache measurements. |
| `SystemInfo` | Read Windows and hardware details from the registry, DXGI and WMI. |
| `SpaceScanner`, `SpaceMapView` | Build and display a read-only folder-size tree and bounded top-40 file list. |
| `RecoveryService`, `RecoveryView`, `Reclaim/` | Native F# source selection and recovered-file pages, with a bundled Reclaim recovery worker. |
| `DriverScanner`, `DriverService`, `DriversView` | Inspect drivers, use Windows Update, export backups, install local INF packages, and request restore points. |
| `OptimizeService`, `OptimizeView` | Present and apply selected Windows settings and debloat actions. |
| `SleepController`, `SleepPlatform`, `SleepView` | Manage monitoring, countdowns, Windows power integration, diagnostic tools, and sleep settings. |
| `StartupView`, `InstalledAppsView`, `VirtualDisksView`, `WindowsLeftoversView`, `PageKit` | Startup, Installed apps, WSL & Docker, and Windows leftovers pages, with their shared row, grid, status, threading, and dialog helpers. `PageKit` also holds the tags, switches, warning banners, empty-list messages, pop-up tips, right-click path menus, Plumbyr's own colors, and button styles (solid for main and destructive actions, outlined for the rest) used across all pages. |
| `Tidy/` (`Tidy.Core`) | Retained C# engine behind those pages, called in-process: startup scanning and switches, app scanning and removal, VHDX measurement and compaction, and Disk Cleanup handlers. |
| `CommandPrompt` | The Command Prompt in Command Center and its shortcuts. |
| `LogFeed` | Batch log lines from any thread for the activity log and the Drivers log. Both keep only their newest lines: about 200,000 and 64,000 characters. |
| `CleaningHistory` | Record cleanup session statistics. |

Startup builds only the Dashboard, Command Center, and the empty cleaner page. `lazyPage` in `MainWindow` builds every other page when it is first opened, and takes part in closing the window only if the page was built. Bundled files, including the cleanup rules, also wait until something needs them. `SleepController` is the exception: it exists from startup, but gets the saved settings when the Sleep page is built, so `--sleep-monitor` opens that page before it starts monitoring. Cleanup rules become `CleanTarget` values; `ScanEngine.AnalyzeTargets()` produces size/count results for review. Selected cleanup runs through `ScanEngine.CleanTargets()`, with session statistics saved through `CleaningHistory`.

### Payloads and user data

`AppFiles` uses Windows' `LocalApplicationData` known folder, normally `%LOCALAPPDATA%\Plumbyr`. Changing the `LOCALAPPDATA` environment variable does not necessarily change the path returned by `Environment.GetFolderPath`.

Embedded files are unpacked under `runtime/<assembly MVID>/` within that data directory, one top-level folder (`win32rules`, `Kudu`, `Drivers`, `Goodnight`, `Reclaim`) at a time, when `AppFiles.get` is first called for a file in it. Each file is then compared with its resource by SHA-256 once per run and replaced through a temporary file if it differs. Keep that comparison: Plumbyr runs these files as administrator from a folder that ordinary programs can write to, so a saved size, date or hash there could be forged. The first `Kudu` call reads the bundled Node twice, so make it off the UI thread. `AppFiles.openRead` reads a resource, such as the icon, without unpacking it.

Each build has its own runtime directory and keeps `in-use.lock` open in it while it runs. Ten seconds after the window opens, a background thread removes the directories of other builds, except those in use. Builds up to 1.0.6 have no lock file, so their directories are kept while another Plumbyr is running.

Writable application data stays outside the extracted payload:

| Path within the data directory | Contents |
| --- | --- |
| `plumbyr_history.db` | Cleanup session statistics: plain text, one line per cleanup. New lines are only ever added, and a damaged line is skipped. |
| `plumbyr_log*.txt` | Rolling application logs. |
| `sleep-settings.json` | Saved sleep preferences. |
| `reports/sleep/` | Sleep diagnostics, event exports, transcripts, and Windows health reports. |
| `sleep-recovery-<pid>.json` | Recovery journal for processes and devices changed by that session. |

### Repository layout

```text
plumbyr/             F# application, assets, and publish profile
plumbyr/Kudu/        Node worker and retained Kudu source
plumbyr/NodeRuntime/ Code-free assembly that carries the bundled Node runtime
plumbyr/Goodnight/   Bundled sleep/health/recovery helpers and QuickOff notice
plumbyr/Reclaim/     Retained MIT recovery engine, Windows worker, and fixtures
plumbyr/Tidy/        Retained MIT C# engine for the startup, apps, WSL & Docker, and leftovers pages
win32rules/          Embedded JSON cleaning rules
scripts/            Publish script and checksum-pinned Node preparation
installer/          Inno Setup installer definition
tests/              Scanner, bridge, UI, helper, and executable smoke checks
dist/               Generated release artifacts (ignored)
.build/             Download cache and verification output (ignored)
```

To extend cleanup coverage, edit or add JSON files in `win32rules/` and rebuild. The app loads embedded rules, rather than rules from its working directory. App rules and `cleanTargets` entries can set `checkFirst` so the group is never preselected. An app rule can also set `closeFirst` (an app name and its process names) so the group is skipped while that app runs. New behavior can also hook `ScanEngine` events or extend `KuduBridge` settings.

## Feature behavior

### Cleanup and browser analysis

Rule-based cleanup groups JSON targets into system, application, developer tool, browser, gaming/GPU, and privacy categories. **Analyze** measures every group on a page, ticked or not. The reclaimable total and **Clean selected** cover only the ticked groups, which are deleted permanently after confirmation. Privacy data is opt-in because removing cookies, history, or application state can sign users out. The scanner never follows a junction or symbolic link inside a rule path. A rule path that is itself a junction, such as a cache moved to another drive, is emptied but kept. Folders that can't be read are logged and skipped, and the group is marked partly unreadable. Only one analysis or cleanup runs at a time. Closing during a cleanup stops it after the current file and saves its totals.

Browser rules cover `Default` and every `Profile N`, found while scanning. Opera splits its data: the profile is under `%APPDATA%` and the caches under `%LOCALAPPDATA%`, directly in the folder in older versions and in `Default` in newer ones. `cacheBase` and `profileAtBase` in [browsers.json](../win32rules/browsers.json) cover that, and [worker.mjs](../plumbyr/Kudu/worker.mjs) does the same for the **Browsers** page.

System groups that cost recovery data or a new download are **Check first**: Prefetch, Windows Update downloads, minidumps, kernel live dumps, the installer patch cache, event logs, and the previous Windows installation. So is Spotify, whose folders hold offline downloads. The event logs listed under `protectedEventLogs` in [misc.json](../win32rules/misc.json), and the archives Windows makes of them, are never deleted. If that list can't be read, every event log is kept.

**Developer tools** ([devtools.json](../win32rules/devtools.json)) covers 38 package, build, test-browser, and editor caches, including npm, pnpm, Yarn, Bun, Deno, NuGet, Gradle, Maven, Cargo, Go, pip, uv, Conda, Playwright, VS Code, and JetBrains IDEs. Paths and notes are adapted from Tidy's cleanup catalog. Ten groups are marked **Check first** and are never preselected, because cleaning them costs a long re-download, a rebuild, or a re-index: NuGet packages, Gradle, Maven, Ivy, Conda, Playwright, Puppeteer, Cypress, JetBrains IDEs, and Android Studio. The confirmation lists any of them that are ticked. Editor and IDE caches are skipped while their editor runs; the confirmation names them and Command Center logs `SKIP (OPEN)`. Settings, credentials, environments, and installed tools stored beside these caches are left alone, such as `.cargo\bin`, Android emulators and debug keys, RubyGems credentials, and the VS Code `User` folder.

The **Browsers** page runs read-only cache analysis. Kudu's retained TypeScript discovers Chromium caches; the bundled Node worker measures paths, logical file bytes, and file counts. The bridge supports cancellation, timeouts, output limits, and incomplete-scan reporting. Logical bytes are not guaranteed reclaimable space. Firefox is not included in this integration. **Open cleanup rules** opens the **Browser Cleanup** page.

Browser analysis can write a JSON report without opening the UI:

```powershell
./dist/win-x64/Plumbyr.exe --analyze-browsers report.json
```

The Node version, architecture, and official archive/executable checksums are pinned in [scripts/node-runtime.json](../scripts/node-runtime.json). [Prepare-Node.ps1](../scripts/Prepare-Node.ps1) prepares the verified runtime for embedding.

### Space map

Choose a drive and select **Scan**, or use **Choose folder** to map a location. Browse size-sorted folders through size bars, breadcrumbs, and **Up**; reveal folders or any of the 40 biggest files in Explorer.

`SpaceScanner` uses an iterative, cancellable walk. Sizes are logical file bytes, junctions/symbolic links are skipped, and unreadable entries are reported. The feature never deletes files. `SpaceMapView` runs scanning in the background with progress and cancellation. Closing the window cancels its scan.

### Sources and recovered files

**Sources** lists local volumes and available physical disks, with read-only refresh and an option to open a disk image. Locked/inaccessible volumes are disabled. The default scans unused space in NTFS, FAT, exFAT, ext2/3/4, and HFS+ volumes. Unsupported or damaged allocation maps fail without falling back to occupied data. Choose **All bytes** explicitly for signature carving, including existing files; use a volume for unused-space scanning rather than an unpartitioned whole disk.

**Recovered files** updates during scanning. Search names, types, and decimal/hex offsets; filter by category; sort by discovery, name, or size; and inspect details and decoded picture previews. Incoming events are batched for 100 ms (nothing is scheduled while none arrive) with a bounded UI processing budget. A cached filter/sort index processes only new candidates until the user changes the filters or sort. The 100-row page keeps existing controls, patches changed selection/status, and inserts/removes/moves only rows whose membership/order changes. New results beyond a full page do not rebuild its controls or reset focus/scroll. Selection counts and bytes update incrementally. Selection persists across filters, and recovery includes all selected results. Original names, timestamps, and fragmentation are retained where filesystem records provide them. Carved files get generated names. No deletion dates are inferred.

Recovery can run while scanning. The worker keeps the original read-only source handle and opens independent cursors for previews/exports. It checks source changes and validates exports, uses portable filenames, and never replaces an existing file. Raw-source size, sector geometry, and backing disks are queried on that handle, without requiring file metadata or resolving the source drive letter again. Raw-source exports require a destination on a verified different physical disk, including when two drive letters share a disk. Unknown destinations and incomplete disk-extent responses are rejected. Image exports can use another folder on the same drive without changing the image. Stop recovery finishes the current file; closing waits for that file before stopping. Scan cancellation keeps found results. Results remain in memory until another scan, worker loss, or exit. A worker restart clears old results and isolates old messages; rapid picture selection uses one decoder with only the latest preview queued.

The F# bridge communicates over local JSON lines with an embedded Windows Rust worker built by `Prepare-Recovery.ps1`. No Reclaim installation, network service, or Rust runtime is needed by users. Sources are read-only, but Plumbyr still extracts its payload and writes its normal logs under LocalApplicationData. Run from another drive and avoid further writes to a drive containing lost data. Most carved formats have a 64 MiB limit; large ZIPs and filesystem-reconstructed files have separate limits. Recovery cannot restore overwritten or TRIM-erased data. See [the integration notes](../plumbyr/Reclaim/README.md).

### Diagnostics, drivers, and Command Center

`SystemInfo` provides Windows and hardware information. The Dashboard reads its hardware summary once, in the background, from the registry, the memory API and DXGI. While it is on screen it also refreshes memory use every 5 seconds and drive use every minute. Its cleanup totals come from `CleaningHistory`. The full diagnostics report also uses WMI, including the slow signed-driver query. Command Center runs a real `cmd.exe` with Plumbyr's rights, using Iciclecreek.Avalonia.Terminal and Windows' pseudoconsole. It starts when the page is first opened, keeps running while other pages are open, restarts after `exit`, and ends with Plumbyr. Shortcuts such as `flushdns` are DOSKEY macros passed on its command line. The **Activity log** tab shows Plumbyr's own messages and diagnostics, which **Export History** saves.

Driver tools scan installed drivers, export a CSV inventory, check driver updates through Windows Update, back up third-party drivers with DISM, and install local INF packages with `pnputil`. Select offered updates and use **Install selected updates** to download/install those exact IDs and revisions through WUA. Each result includes success, completed-with-errors, failure, unavailable, not-attempted, or unconfirmed status, with HRESULTs and restart reporting. The default restore-point option requires a verified new restore point; it can be turned off before confirming installation. Stop and Close wait for the current Windows operation, including a local INF installation, and preserve completed results. Cancelling a driver backup stops DISM and can leave an incomplete backup. No automatic restart is requested. Driver and optimization pages can also request a system restore point separately.

### Windows optimization

The optimization service is an F# port of Swept's Windows 10/11 tweaks. Options cover telemetry, advertising, background applications, Game DVR, power plans, built-in application debloat, and related settings. It uses registry values and stock Windows tools.

The UI requests a restore point first by default. If creating one fails, the app logs the failure and continues; a restore point is not guaranteed, and the confirmation says so. Cancel and Close wait for the current step, then skip the rest. Review selected changes and their results in Command Center.

### Startup, installed apps, WSL & Docker, and Windows leftovers

These pages run on the retained `Tidy.Core` engine. Plumbyr already runs as administrator, so the pages call the engine directly instead of through Tidy's elevated helper. Each page lists what it found before anything changes. Startup, Installed apps, and WSL & Docker scan when first opened; Windows leftovers measures only on request. Each page exposes its Windows calls as a backend record that tests replace.

**Startup** lists Run keys, Startup folders, Store app startup tasks, and scheduled tasks that run at sign-in, which Task Manager leaves out. Items that are running are sampled for memory and CPU for five seconds; the numbers describe current use and promise no speed-up. **Check sign-in** reads the records Windows keeps under `System32\wdi\LogFiles\StartupInfo`: each program's CPU time and disk reads in the first minutes after the last sign-in, the data behind Task Manager's startup impact rating. Turning an item off or on flips the switch Windows already has for it, so nothing is deleted and Task Manager, Settings, or Task Scheduler can undo the change. A refused switch returns the item to its previous state and logs the reason.

**Installed apps** lists Store apps and the programs in Settings > Apps, leaving out runtimes, drivers, codecs, and Store components. It marks preinstalled extras from Tidy's catalog and apps not opened in 90 days, using the launch history Explorer keeps for Start, the taskbar, and File Explorer (UserAssist). When Windows' launch tracking is off, only the **Not opened in 90 days** filter says so, with a button that opens the Windows setting. Nothing is selected until the user selects apps or uses **Select safe extras**. After confirmation, apps are removed one at a time. Store apps are removed for the current account through the package manager; desktop programs run their own uninstaller, the one Settings > Apps opens. Uninstalled apps can't go to the Recycle Bin. **Stop after current** and Close wait for the running uninstaller. Removed rows stay marked until the next scan; failed rows keep their selection and show the reason.

**WSL & Docker** finds the disk images of WSL distros and Docker Desktop and reads each VHDX block allocation table to show what compacting gives back, without starting or stopping anything. Compaction names the running distros in its confirmation. If Docker Desktop is running, a selected Docker disk is trimmed first so its free blocks can be returned, then Docker Desktop is stopped. WSL is then shut down, and each disk is compacted through Windows' virtual disk API. Data inside the disks does not change. Close waits for compaction; results are saved to cleanup history and the disks are scanned again.

**Windows leftovers** offers 11 of Windows' Disk Cleanup handlers on the system drive: Windows Update Cleanup, Delivery Optimization files, the previous version of Windows, setup and upgrade leftovers, logs, crash dumps, and old driver packages. **Check sizes** asks each handler what it would free; Windows Update Cleanup can take several minutes. Only items with something to remove can be selected. After confirmation, each selected handler removes its own files, as Disk Cleanup and Storage Sense run it; Plumbyr passes the handlers no paths. Removed files can't go to the Recycle Bin. Handlers run on single-threaded apartment threads, which these COM objects expect. Stop finishes the current handler first; Close waits only while cleaning. Results are saved to cleanup history.

[The integration notes](../plumbyr/Tidy/README.md) list what was retained and changed. winget app updates and Tidy's other features are not included.

### Sleep controls and reports

Goodnight's features are available in five tabs: **Sleep settings**, **Diagnostics**, **System health**, **Sleep mode**, and **QuickOff sleep**.

Monitoring starts paused on a normal launch. **Start monitoring** applies the saved settings. The power button is always an allowed wake source; optional sources include lid/display, keyboard, mouse, touchpad, power-cable changes, and other wake events. Settings also cover wake logging, a lid-close delay, application suspension, and device control.

Goodnight's return-to-sleep behavior turns the display off. Windows and the hardware determine the resulting sleep state. The sleep-mode page reports the states Windows exposes; it does not force Modern Standby or change firmware capabilities.

**QuickOff sleep** preserves Goodnight's compatibility command and may hibernate. Delays are 5, 15, or 30 seconds. **Cancel sleep** is available across sleep tabs and in the sidebar while browsing other sections. Closing cancels a pending countdown. Monitoring pauses before dispatch and stays paused after return or failure; saved settings are kept.

Diagnostic collection includes power settings, wake sources, devices, recent events, a sleep study where supported, a 60-second energy analysis, and a console transcript. Use **Cancel diagnostics** to stop collection; partial reports are kept. Closing during collection stops the collector and its child processes, then closes automatically after cleanup.

**Check Windows** runs DISM CheckHealth/ScanHealth and SFC verification without repairs. **Repair Windows** asks for confirmation before running DISM RestoreHealth and SFC `/scannow`, which can replace Windows files, download repair content, and require a restart. Tools pause monitoring and cannot overlap QuickOff. Windows health tools and a dispatched power command must finish before normal exit.

Enabling sign-in startup creates the `PlumbyrSleep` scheduled task. It opens Plumbyr with `--sleep-monitor` to start monitoring. Reports and settings use the paths listed under [Payloads and user data](#payloads-and-user-data).

#### Sleep implementation and recovery

`SleepController` owns monitoring state, cancellable countdown/lid/wake timers, tool exclusion, and pause/close recovery. `ISleepPlatform` isolates Windows effects for tests. `SleepPlatform` serializes Kernel-Power events and native lid/suspend callbacks, launches embedded helpers, and retains process handles and changed device IDs for restoration.

Application and device controls are opt-in. Changes are restored on resume, display-on, Pause, settings changes, and normal exit. Only current-session, noncritical applications outside Windows are considered; Plumbyr, its ancestors/children, Windows shells, and its recovery helper are excluded. Only devices that were enabled are changed, and disabling is not persisted across reboot. A separate journal-based helper attempts restoration after unexpected exit.

`SleepWindowLifetime` requests collector cancellation on Close and retries window closure after cleanup finishes. Process execution runs off the UI thread, output-pipe draining is bounded, and report text is batched to keep Close/Cancel responsive. Actual sleep and wake transitions require manual validation on the target hardware.

## Verification

Run these checks from the repository root. The fixtures exercise analysis, UI behavior, and lifecycle handling without running Windows repairs or putting the host to sleep.

### Sleep controls and bundled helpers

```powershell
dotnet run --project tests/SleepSmoke/SleepSmoke.fsproj -c Release
./tests/GoodnightScriptsSmoke.ps1
```

The sleep check covers countdown timing/cancellation, duplicate requests, launch failures, tool exclusion, pause/close recovery, wake-source policy, lid-open cancellation, saved settings, and all five themed pages at two widths. It verifies Close/Cancel during collection, Close after completion/failure, and cleanup of real fixture child processes. Native Windows listeners are registered read-only; host applications and devices are not suspended or disabled.

Embedded helpers are resolved through `AppFiles.get`, compared with source, and checked for syntax, Check/Repair command plans, and empty-journal recovery. The standalone helper script can also run these safe checks against the source scripts. Rendered previews are written to `.build/sleep-*.png`.

### Space map

```powershell
dotnet fsi tests/SpaceScannerSmoke.fsx
dotnet run --project tests/SpaceMapUiSmoke/SpaceMapUiSmoke.fsproj -c Release
```

Scanner fixtures cover nested/deep totals, hidden/system files, empty locations, the top 40 files, links, cancellation, and read-only behavior. The headless UI check renders the page and verifies folder selection, drill-down, breadcrumbs, **Up**, and cancellation. Its preview is written to `.build/space-map-ui.png`.

### Recovery

```powershell
cargo test --locked --manifest-path plumbyr/Reclaim/Cargo.toml --target-dir .build/recovery
dotnet run --project tests/RecoverySmoke/RecoverySmoke.fsproj -c Release
```

The retained engine tests exercise allocation maps, fragmented/deleted files, corruption, read-only aligned reads, independent cursors, previews, no-clobber exports, incomplete extent lists, pinned source disks, and same-physical-disk rejection. The F# smoke check uses the actual embedded worker with synthetic images, including a formatted ext4 deletion fixture. It verifies byte-exact exports, source hashes, unsupported-map errors, native source/image selection, filtering, persistent selection, previews, cancellation, and closing during recovery. It also exports/previews during a running scan, forcibly terminates a private fixture worker, verifies pending requests fail, restarts and rescans, and checks that the UI clears stale results. A separate controlled protocol fixture streams 5,000 new candidates while checking visible row identity, selection, keyboard focus, scroll position, sorted insertion, and status updates. No host drive is scanned or written. Source discovery and destination classification only query host drive metadata. Rendered pages are saved as `.build/recovery-*.png` at two widths. Live raw-device access, USB removal, and real NTFS/FAT/exFAT recovery still require the disposable-drive validation described in [the integration notes](../plumbyr/Reclaim/README.md).

### Startup, installed apps, WSL & Docker, and Windows leftovers

```powershell
dotnet run --project tests/TidyCore/Tidy.Core.Tests.csproj -c Release
dotnet run --project tests/TidyPagesSmoke/TidyPagesSmoke.fsproj -c Release
```

The retained Tidy engine tests use fake user profiles and test disk images. They cover startup discovery across Run keys, Startup folders, Store app manifests, and sign-in tasks; Windows' own startup switches; sign-in records and running-program measurement; preinstalled-app matching and launch history; and WSL/Docker disk discovery, VHDX measurement, the trim, stop, and shutdown order before compaction, and refusals when Docker or WSL won't let go. One test measures the real Delivery Optimization handler and is skipped where that handler has nothing to measure. The headless page check replaces each page's backend and changes nothing on the host. It verifies sorting, filters, Windows' own startup switches and refused switches, sign-in matching, nothing preselected, confirmations, one-at-a-time removal and failures, compaction only of disks worth compacting, size checks before selection, and Disk Cleanup handlers on STA threads. Rendered pages are saved as `.build/tidy-*.png`.

### Cleanup rules and scanner

```powershell
dotnet run --project tests/CleanupRulesSmoke/CleanupRulesSmoke.fsproj -c Release
```

The rules check parses and loads every rule file, rejects one with a mistyped setting, and confirms that `devtools.json` is embedded. It verifies that Developer tools has all 31 of Tidy's dev-tool caches, the expected Check first and close-first groups, and the default selection. Every developer path must stay inside the user folder, overlap no other rule, and never reach 60 listed settings, credential, environment, and tool folders. Scanner fixtures in a temporary folder cover wildcard caches beside IDE settings, a cache moved behind a junction, a link inside a cache, a group skipped while its app runs, an unreadable folder, protected event logs, and cancellation. A headless check of the main window covers building pages only when opened, selection, Browser Cleanup navigation, and one task at a time; it measures this PC's browser caches but cleans nothing. Add `-- --this-pc` to list, read-only, which developer caches exist on the current PC, and to open the pages that scan when opened.

### Browser bridge and portable executable

After publishing:

```powershell
dotnet fsi tests/KuduBridgeSmoke.fsx
```

The bridge check covers fixture measurements, missing dependencies, cancellation, timeouts, output limits, and worker errors using the embedded runtime.

From an administrator PowerShell:

```powershell
./tests/SingleFileSmoke.ps1
```

The portable check copies only the EXE into a fresh fixture directory, clears PATH, disables external .NET lookup, verifies browser analysis, and removes its own fixture files. Browser fixture paths follow the child's `LOCALAPPDATA` environment variable. The extracted application payload uses Windows' LocalApplicationData known folder, which may differ; the check does not guess that path or assume only one extracted build exists.

## Release pipeline

[release.yml](../.github/workflows/release.yml) builds on a GitHub Windows runner, runs every check under [Verification](#verification), builds an Inno Setup installer, and publishes:

- `Plumbyr-<version>-setup.exe` — installer for Program Files and the Start menu, with an uninstaller.
- `Plumbyr-<version>-portable.exe` — self-contained executable.
- `SHA256SUMS.txt` — checksums for the executables.

Trigger a release by pushing a version tag or running **Release** from the Actions tab:

```powershell
git tag v1.1.0
git push origin v1.1.0
```

The installer definition is [installer/Plumbyr.iss](../installer/Plumbyr.iss). JavaScript actions in the workflow declare Node 24; this action runtime is separate from the application runtime pinned in `scripts/node-runtime.json`. Build steps use Windows PowerShell where needed to avoid inheriting PowerShell 7 module paths into Windows PowerShell helpers.

## Third-party code and licenses

Plumbyr distributions are licensed under [GPLv3](../LICENSE), with original Plumbyr code retaining its GPL-3.0-or-later grant. Retained third-party notices remain with their code:

- **StellarHub:** driver inventory, Windows Update search, and selected-update installation are adapted from StellarHub 1.0.0 under GPL-3.0-only. [Full GPL text](../LICENSE). Both helpers and the license are embedded in the portable app. `DriverScanner` isolates read-only scans, reports failures/partial results explicitly, bounds worker output and time, and caches only complete validated results. `DriverInstaller` preserves per-update outcomes, uses cooperative stopping, and records each attempt under `driver-installs/`. Driver task cancellation retains the busy slot until the worker stops. Run `dotnet run --project tests/DriverSmoke/DriverSmoke.fsproj -c Release` for scanner, selected installation, cache, process-lifetime, and headless UI checks.

- **Kudu:** only the TypeScript modules and browser definitions used for discovery are retained. Its MIT notice is in [plumbyr/Kudu/vendor/LICENSE](../plumbyr/Kudu/vendor/LICENSE).
- **Swept:** `OptimizeService.fs` adapts `cleaner_optimize.py` from [Swept](https://github.com/vladcodex/swept), MIT, copyright 2026 vladcodex. The notice is preserved at the top of [OptimizeService.fs](../plumbyr/OptimizeService.fs).
- **Roomy:** `SpaceScanner` and `SpaceMapView` adapt Roomy's `SpaceScanner` and `SpaceMapVM`, MIT, copyright 2026 krezio. The notice is preserved in [SpaceScanner.fs](../plumbyr/SpaceScanner.fs) and embedded in the assembly.
- **Reclaim:** the Windows recovery engine and project-owned fixtures are retained from Reclaim 0.2.4, MIT, copyright 2026 Reclaim contributors. [Provenance and changes](../plumbyr/Reclaim/README.md); [license](../plumbyr/Reclaim/LICENSE), also embedded in the payload. Sources and Recovered files are implemented in F#/Avalonia.
- **Tidy:** the engine behind Startup, Installed apps, WSL & Docker, and Windows leftovers is retained as the C# `Tidy.Core` library from a 2026-12-17 snapshot of [Tidy](https://github.com/baala3/tidy), MIT, copyright 2026 Bala (baala3). Tidy credits [Purge for Mac](https://github.com/jithin-sabu/purge-app), MIT, copyright 2026 Jithin Sabu, for parts of its code. [Provenance and changes](../plumbyr/Tidy/README.md); [license](../plumbyr/Tidy/LICENSE) and [notices](../plumbyr/Tidy/THIRD-PARTY-NOTICES.md), both embedded in `Tidy.Core.dll`. The pages are implemented in F#/Avalonia. [win32rules/devtools.json](../win32rules/devtools.json) adapts the dev-tool entries of Tidy's cleanup catalog.
- **Goodnight and QuickOff:** helper provenance and integration notes are in [plumbyr/Goodnight/README.md](../plumbyr/Goodnight/README.md). QuickOff's MIT notice is in [QuickOff-LICENSE.txt](../plumbyr/Goodnight/QuickOff-LICENSE.txt) and embedded with the helpers.
- **Iciclecreek.Avalonia.Terminal:** the terminal in Command Center, with its XTerm.NET and Porta.Pty libraries, comes from NuGet ([source](https://github.com/tomlm/Iciclecreek.Avalonia.Terminal), MIT).
- **Node:** the license and dependency notices are embedded from the checksum-verified official archive prepared by `Prepare-Node.ps1`.
