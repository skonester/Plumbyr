<img src="plumbyr/Assets/icon.png" width="96" height="96" align="right" alt="Plumbyr logo" />

# Plumbyr

**A free, open-source CCleaner alternative for Windows.**

Reclaim disk space, find storage hogs, and troubleshoot your PC from one app. Preview cleanup results and choose what changes.

[![Latest release](https://img.shields.io/github/v/release/skonester/Plumbyr?label=release)](https://github.com/skonester/Plumbyr/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/skonester/Plumbyr/total)](https://github.com/skonester/Plumbyr/releases)
[![Release build](https://github.com/skonester/Plumbyr/actions/workflows/release.yml/badge.svg)](https://github.com/skonester/Plumbyr/actions/workflows/release.yml)
[![License: GPLv3](https://img.shields.io/badge/license-GPLv3-blue)](LICENSE)
[![Windows 10 and 11 x64](https://img.shields.io/badge/Windows-10%20%26%2011%20x64-0078D4)](#get-started)

**[Download the latest release](https://github.com/skonester/Plumbyr/releases/latest)** · [Is it safe?](#is-it-safe) · [Report a bug](https://github.com/skonester/Plumbyr/issues) · [Technical guide](docs/architecture.md)

![Plumbyr's Dashboard, with cleanup totals, hardware details, memory and drive use](docs/images/dashboard.png)

| Clean only what you tick | Choose your Windows tweaks |
| --- | --- |
| ![App Cleanup listing application caches, with Analyze and Clean selected buttons](docs/images/cleaner.png) | ![Windows Optimization, with a description of each tweak and an option to create a restore point first](docs/images/optimize.png) |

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

**Windows 10 (version 2004 or later) or Windows 11, x64. Administrator access is required.**

1. Open [Releases](https://github.com/skonester/Plumbyr/releases/latest) and download the **setup** executable to install, or the **portable** executable to run directly.
2. [Check your download](#check-your-download). It takes a minute.
3. Launch Plumbyr. [Windows will probably warn you](#what-windows-may-show-you) before it opens.
4. Choose a cleanup category, select **Analyze**, review the results, then clean the items you want to remove.

To look around without deleting anything, start with **Space map**.

## Is it safe?

Plumbyr runs as administrator and deletes files, so it's right to be careful with it. Here is what it does, and how to check.

- **You can read the code.** Everything is in this repository. GitHub builds each release from it with a [public workflow](.github/workflows/release.yml), and the [build logs](https://github.com/skonester/Plumbyr/actions/workflows/release.yml) are public too.
- **No ads, account or telemetry.** Plumbyr doesn't send your data anywhere. It goes online only through Windows: Windows Update when you check for or install drivers, and Windows' repair tools if they need replacement files. Commands you type in Command Center can go online too.
- **Nothing is cleaned until you confirm.** **Analyze** only measures. Privacy data, and groups marked **Check first**, are never ticked for you.
- **It doesn't start with Windows** unless you turn on sign-in start on the Sleep page.

### Why it needs administrator access

Windows protects many of the things Plumbyr works with: system temporary files, Windows Update leftovers, drivers, restore points, and the raw disk access that file recovery uses. The whole app runs as administrator, including Command Center, so a command you type there has full control of your PC.

![Command Center running the Windows Command Prompt](docs/images/command-center.png)

### What Windows may show you

Plumbyr's executables **aren't digitally signed**, so Windows can't confirm who published them. Check your download before you continue past any of these messages.

| What you see | What it means | What to do |
| --- | --- | --- |
| Your browser says the file isn't commonly downloaded | Each new release starts with no reputation at Microsoft. | Keep the file, then check it. |
| **Windows protected your PC** (SmartScreen) | The same reason: an unsigned file that Windows hasn't seen often. | If the checksum matches, select **More info**, then **Run anyway**. |
| **Do you want to allow this app to make changes?** with **Unknown publisher** | The administrator prompt. It appears each time you open Plumbyr. | Select **Yes** if you just opened Plumbyr yourself. |
| **Smart App Control** blocks it (Windows 11) | It blocks unsigned apps that Microsoft doesn't know, and [has no exception for a single app](https://support.microsoft.com/windows/smart-app-control-faq-285ea03d-fa88-4d56-882e-6698afdb7003). | We don't recommend turning it off just for Plumbyr. |
| **Controlled folder access** blocks a change | Ransomware protection stops unfamiliar apps from changing protected folders. | Leave it blocked, or allow Plumbyr in Windows Security if you want that cleanup. |
| **Windows Security names a threat** | It may be a false alarm, but don't assume so. | Don't run the file. See below. |

Some of what Plumbyr does can look suspicious to antivirus software, because malware does similar things:

- It unpacks its bundled tools to `%LOCALAPPDATA%\Plumbyr\runtime`, including Node.js, the file recovery engine and PowerShell scripts.
- It runs some of those PowerShell scripts with `-ExecutionPolicy Bypass`, because they aren't signed either.
- It deletes many files at once, reads disks directly to recover files, and can change Windows' privacy and startup settings.

**If your antivirus names a threat,** leave the file quarantined and compare its checksum. If it doesn't match, delete the file. If it matches, [open an issue](https://github.com/skonester/Plumbyr/issues) with the threat name and the Plumbyr version. You can also [send the file to Microsoft](https://www.microsoft.com/wdsi/filesubmission) for analysis. **You never need to turn off your antivirus to use Plumbyr.**

### Check your download

Download only from this repository's [Releases](https://github.com/skonester/Plumbyr/releases) page. Each release includes `SHA256SUMS.txt`. Open PowerShell in your download folder and run:

```powershell
Get-FileHash .\Plumbyr-*.exe -Algorithm SHA256 | Format-List Path, Hash
```

The hash must match the line for that file in `SHA256SUMS.txt`; capital letters don't matter. A match means you have the same file that is on the release page. For a second opinion, right-click the file and scan it with Microsoft Defender, or upload it to [VirusTotal](https://www.virustotal.com/).

### Before you clean

- Cleaned files are **permanently deleted**. They don't go to the Recycle Bin.
- Cleaning privacy data can sign you out of apps and websites.
- Compacting WSL or Docker disks shuts WSL down and quits Docker Desktop first.
- QuickOff may hibernate your PC instead of putting it to sleep.
- Create a restore point before applying Windows tweaks; the option is on by default. A restore point doesn't bring back cleaned files.

### Remove Plumbyr

Uninstall it from **Settings > Apps**, or delete the portable executable. If you turned on sign-in start, turn it off on the Sleep page first. Your cleanup history and logs stay in `%LOCALAPPDATA%\Plumbyr`; delete that folder to remove everything.

## Help and development

Found a problem or have an idea? [Open an issue](https://github.com/skonester/Plumbyr/issues).

For build instructions, feature details, tests, release packaging, and third-party credits, see the [architecture and contributor guide](docs/architecture.md).

P.L.U.M.B.Y.R stands for **Plumbing Linked Universal Maintenance & Binary Yield Reclaimer**. Distributed under [GPLv3](LICENSE); original Plumbyr code is GPL-3.0-or-later.
