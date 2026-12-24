# Tidy engine (Tidy.Core)

Retained from a snapshot of Tidy's `main` branch taken 2026-12-17, upstream
https://github.com/baala3/tidy, copyright 2026 Bala (baala3), under the MIT license in
`LICENSE`. Tidy credits Purge for Mac (MIT) for parts of its code; that notice is in
`THIRD-PARTY-NOTICES.md`. Both files are embedded in `Tidy.Core.dll`, so every copy of
the compiled engine carries them.

Plumbyr calls this C# library in-process from F#: it is a project reference of
`Plumbyr.fsproj`, not a separate worker. Tidy's WinUI app is not used; the Startup,
Installed apps, WSL & Docker and Windows leftovers pages are written in F#/Avalonia
(`StartupView.fs`, `InstalledAppsView.fs`, `VirtualDisksView.fs`, `WindowsLeftoversView.fs`).

## Developer tools rules

`win32rules/devtools.json` adapts the 31 `dev_tools` entries of Tidy's
`Catalog/catalog.json` into Plumbyr's rule format. It is data, not code from this
folder. The catalog itself keeps only its `windowsCleanup` section. The conversion:

- Tidy's `{Local}`, `{Roaming}` and `{Home}` become `${LOCALAPPDATA}`, `${APPDATA}`
  and `${HOME}`. Wildcard paths such as `JetBrains\*\caches` keep their `*`.
- `"tier": "medium"` becomes `"checkFirst": true`, so the group is never preselected.
- `closeFirst` keeps Tidy's app name and process names; Plumbyr skips the group while
  one of them runs, where Tidy asked you to close the app.
- Explanations become the rules' descriptions, with small changes where a group also
  covers Plumbyr's own paths (VS Code logs, Gradle daemon logs, older npm and pnpm
  locations).

Plumbyr's earlier dev rules moved into the same file. Where they looked in the wrong
folder, Tidy's paths are used: npm (Plumbyr's Roaming folder stays, for older npm), pnpm,
Bun, Composer, Deno (whose rule also deleted Deno apps' saved storage), JetBrains and
Visual Studio, whose per-version folders Plumbyr never matched. Tidy's fuller path lists
extend Plumbyr's for Yarn, Cargo, Go, Gradle, Conda, VS Code and Cursor. Seven groups are
Plumbyr's alone: node-gyp, Android Studio (now matched by `AndroidStudio*\caches`),
Windsurf, Sublime Text, RubyGems, AWS CLI and Google Cloud CLI. The RubyGems rule no longer
deletes all of `~/.gem`, which also holds gems installed for your account and your
`credentials`; it now covers only the spec cache and per-version `cache` folders.

## What is retained

| Folder | Used by |
| --- | --- |
| `Startup/` | Startup: scanning Run keys, Startup folders, Store startup tasks and sign-in tasks; Windows' own on/off switches; memory/CPU sampling and sign-in records. |
| `Apps/` | Installed apps: Store and desktop app scanning, launch history, preinstalled-extra catalog, removal through the package manager or the app's own uninstaller. |
| `VirtualDisks/` | WSL & Docker: VHDX block-table measurement, WSL/Docker disk discovery and compaction. |
| `WindowsCleanup/DiskCleanupHandlers.cs`, `Catalog/` | Windows leftovers: Windows' Disk Cleanup handlers and the catalog of the handlers that may be run. |
| `Platform/`, `Models/SafetyLevel.cs`, `Scanning/FolderSizer.cs`, `Deletion/CleanResult.cs` | Shared helpers the above depend on. |

## Integration changes

- Removed everything the four pages don't use: the updater, settings, scheduling and
  background runs, winget app updates, photos, duplicates, large files, OneDrive,
  installers, leftovers, Space Map, cache and project scanning, the Recycle Bin
  deleter and its safety policies, and the elevated helper (`ElevatedHelper`,
  `ElevatedMessage`, `ElevatedStartup`). Plumbyr runs as administrator, so it calls
  `StartupSwitch`, `SignInRecords` and `DiskCleanupHandlers` directly. The pages run
  Disk Cleanup handlers on an STA thread, as the helper's STA main thread did.
- `Catalog/catalog.json` keeps only its `windowsCleanup` section, and `CleanupCatalog.cs`
  only the matching types. `Apps/apps.json` drops the `leftovers` and `selfUpdating`
  sections, and `AppCatalog.cs` the matching members (`KnownLeftover`, `Leftovers`,
  `SelfUpdating`, `UpdatesItself`).
- `Deletion/CleanResult.cs` holds `CleanResult` and `CleanFailure`, moved out of the
  removed `FileDeleter.cs` unchanged.
- `CoreJsonContext.cs` lists only the retained catalogs.
- User-facing messages that named Tidy name Plumbyr (`AppRemover`, `StartupItem`,
  `VirtualDiskCompactor`).
- `Tidy.Core.csproj` drops the winget package reference and `AllowUnsafeBlocks`
  (nothing retained needs them) and embeds `LICENSE` and `THIRD-PARTY-NOTICES.md`.
- `Directory.Build.props` is Tidy's own: warnings are errors with the latest
  recommended analyzers. It applies to this folder only, so Plumbyr's F# build is unaffected.

## Tests

`tests/TidyCore` retains Tidy's Startup, Apps and VirtualDisks tests, minus the
elevated-helper tests, and adds two Windows cleanup tests: the catalog's entries, and a
real Delivery Optimization measurement that is skipped where it has nothing to measure.
Run from the repo root:

```powershell
dotnet run --project tests/TidyCore/Tidy.Core.Tests.csproj -c Release
```

`tests/TidyPagesSmoke` drives the four F# pages headless with stand-in backends, so it
reads and changes nothing on the PC:

```powershell
dotnet run --project tests/TidyPagesSmoke/TidyPagesSmoke.fsproj -c Release
```
