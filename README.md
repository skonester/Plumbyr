<img src="plumbyr/Assets/icon.png" width="96" height="96" align="right" alt="Plumbyr logo" />

# Plumbyr

**A free, open-source CCleaner alternative for Windows.**

Reclaim disk space, find storage hogs, and troubleshoot your PC from one app. Preview cleanup results and choose what changes.

[![Latest release](https://img.shields.io/github/v/release/skonester/Plumbyr?label=release)](https://github.com/skonester/Plumbyr/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/skonester/Plumbyr/total)](https://github.com/skonester/Plumbyr/releases)
[![Release build](https://github.com/skonester/Plumbyr/actions/workflows/release.yml/badge.svg)](https://github.com/skonester/Plumbyr/actions/workflows/release.yml)
[![License: GPLv3](https://img.shields.io/badge/license-GPLv3-blue)](LICENSE)
[![Windows 10 and 11 x64](https://img.shields.io/badge/Windows-10%20%26%2011%20x64-0078D4)](#get-started)

**[Download the latest release](https://github.com/skonester/Plumbyr/releases/latest)** · [Report a bug](https://github.com/skonester/Plumbyr/issues) · [Technical guide](docs/architecture.md)

## Why use Plumbyr?

- **Clean with a clear picture.** Analyze temporary files and application, browser, and gaming caches. Review file counts and sizes before cleaning selected items.
- **Clear developer caches.** Developer tools covers 38 package, build, and editor caches, from npm, NuGet, Gradle, pip, Cargo, and Go to Playwright browsers and JetBrains indexes. Caches that cost a long re-download are never preselected, and editor caches wait until the editor is closed.
- **Find where your storage went.** Explore drives and folders in Space map, drill into the largest folders, and reveal any of the 40 biggest files in Explorer.
- **Free the space Windows, WSL, and Docker hold on to.** Check what Windows' own Disk Cleanup can remove, such as old update files or your previous version of Windows. Compact WSL and Docker Desktop disks, which don't shrink by themselves when you delete files inside them.
- **Recover deleted files.** Choose a drive or disk image in Sources, review found files and picture previews, then recover selected files to another drive.
- **Investigate Windows and sleep problems.** Collect hardware and power reports, inspect wake sources, and run separate Windows health checks or repairs. Sleep controls include monitoring and a cancelable QuickOff countdown.
- **Keep maintenance tools together.** Inspect installed drivers, check Windows Update for driver updates, back up drivers, and use Command Center for diagnostics and commands.
- **Control what starts and what stays installed.** See each startup item's memory and CPU use and what it cost at your last sign-in, then turn it off with Windows' own switch. Find preinstalled extras and apps you haven't opened in 90 days, and uninstall the ones you choose.
- **Choose your Windows tweaks.** Apply selected privacy, background-app, advertising, and gaming settings, with an option to create a restore point first.
- **Take it with you.** Use the portable executable or the installer. The published app includes its runtimes; you don't need to install .NET or Node separately.

## Get started

**Windows 10 or 11, x64. Administrator access is required.**

1. Open [Releases](https://github.com/skonester/Plumbyr/releases/latest) and download the **setup** executable to install, or the **portable** executable to run directly.
2. Launch Plumbyr and approve the Windows administrator prompt.
3. Choose a cleanup category, select **Analyze**, review the results, then clean the items you want to remove.

For a look at disk usage without deleting anything, start with **Space map**. Use **Browsers** to inspect Chromium browser caches, or **Sleep** to investigate sleep and wake behavior.

Cleanup permanently deletes selected files. Privacy-data cleanup can sign you out of apps and websites. Compacting WSL or Docker disks shuts WSL down and quits Docker Desktop first. QuickOff may hibernate depending on your PC.

## Help and development

Found a problem or have an idea? [Open an issue](https://github.com/skonester/Plumbyr/issues).

For build instructions, feature details, tests, release packaging, and third-party credits, see the [architecture and contributor guide](docs/architecture.md).

P.L.U.M.B.Y.R stands for **Plumbing Linked Universal Maintenance & Binary Yield Reclaimer**. Distributed under [GPLv3](LICENSE); original Plumbyr code is GPL-3.0-or-later.
