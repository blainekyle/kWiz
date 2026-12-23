![kWiz Logo](docs/kwiz.svg)

# kWiz

**`kWiz`** is a fast, open-source Windows disk space analyzer, duplicate finder, and storage snapshot diff tool.

It reads the NTFS Master File Table (`$MFT`) directly to scan terabyte-scale local drives in seconds—reaching rough parity with native `$MFT` scanners in preliminary single-drive testing (~19s on a ~2.8M-file, ~853 GB populated 1 TB NTFS volume)—while automatically falling back to multi-threaded Win32 directory scanning for network shares and non-NTFS volumes. It runs as a single portable `.exe` with zero background services, installers, or telemetry.

![kWiz Main Window](docs/screenshot.png)

---

## Quick Start

1. Run **`kWiz.exe`**.
   - Launch elevated (**Run as Administrator**, or accept the startup prompt) for direct NTFS `$MFT` speed on local drives, or continue unelevated in Win32 fallback mode.
2. Pick a drive—or paste any local folder or `\\server\share` UNC path—and click **Scan**.
3. Explore disk usage across the synchronized **Directory Tree**, **Treemap**, and **File Extension Breakdown**.

---

## Functionality & Speed

- **Direct NTFS `$MFT` Engine + Automatic Fallback:** Scans local NTFS volumes directly from `$MFT` records (including fragmented `$ATTRIBUTE_LIST` extents) and seamlessly switches to parallel Win32 enumeration on SMB/UNC shares, exFAT, FAT32, ReFS, or unelevated sessions.
- **Hardware-Aware & Throttled I/O:** Automatically adapts read concurrency for NVMe/SATA SSDs versus rotational HDDs, with selectable **`Fast`**, **`Balanced`**, and **`Low`** throttle modes so scans can be paced alongside active foreground workloads.
- **Synchronized Views:** Clicking a tile in the squarified Treemap highlights and scrolls to that file or folder in the tree; double-clicking zooms the Treemap into any directory subtree; the extension panel breaks down total bytes and file counts by file type.
- **Sub-500 KB Binary Footprint:** Built strictly on stock .NET 8 and native Win32 APIs with zero third-party NuGet packages—the entire framework-dependent single-file `kWiz.exe` (`$MFT` engine, treemap, duplicate finder, snapshot diffing, multi-size icon, and CLI) compiles to **~498 KB** (with an optional self-contained build when bundling the .NET runtime for bare machines).

---

## Quality-of-Life Differentiators

- **In-Place Cleanup (No Lost Context):** Moving items to the Recycle Bin or permanently deleting subfolders updates parent sizes, `% of Parent` bars, and the Treemap **in place**—expanded directories stay open, scroll position is preserved, and Treemap zoom never resets back to the drive root.
- **Fast 4-Stage Duplicate Finder (Cloud-Safe):** One-click **Duplicates** scan runs a progressive cascade (`File Size` -> `8 KB head/tail hash` -> `16 KB midpoint sample (>1 MB)` -> `Full SHA-256`) so only true byte-identical candidates require full-file reads. Automatically skips dehydrated cloud placeholders so OneDrive/Dropbox files are never accidentally downloaded, and switches straight into a **Duplicates-Only paired view** sorted largest-first with full parent paths side-by-side.
- **Snapshot Diffing ("Where Did My Disk Space Go?"):** Save compact `.json.gz` drive snapshots and compare any past snapshot against your live scan—or diff two saved snapshots—to see **which directories and files grew, shrank, were added, or were deleted, when, and associated owner/profile** (via live NTFS ACL owner lookup when present on disk, or user-profile path attribution for deleted and offline items), with unchanged folders tucked out of the way.
- **Cloud, System & Reparse Noise Filtering:** Show or hide **Hydrated Cloud Files**, **Dehydrated Cloud Files**, **Protected System Files**, **Registered Application Directories** (`Program Files`, `AppData`, Registry `App Paths`), **System/User `PATH` Directories**, **Hidden Items**, **NTFS Junctions**, **Symlinks**, and **Locked/Unenumerated Folders** to focus on safe-to-reclaim user space without double-counting junctions.
- **Instant Right-Click Menu:** Never hangs waiting on slow Windows shell extensions. Core actions (`Copy`, `Copy Path`, `Properties`) open immediately while directory actions (`Open in Explorer`, `Windows Terminal / PowerShell`, `Treemap Zoom`, `Subtree Scan / CSV Export`) populate asynchronously.
- **Background System Tray Offload:** Check **`Run in Background (System Tray)`** before starting multi-gigabyte Recycle Bin or delete operations to minimize `kWiz` to a progress tray icon (streaming granular per-file `%`, `MB/s`, and `ETA` on permanent deletes and multi-item batches, plus completion notifications; single-folder Recycle Bin moves delegate atomically per top-level target to the Windows shell).
- **Guardrailed Multi-Selection:** Supports standard multi-select (`Ctrl+Click`, `Shift+Click`, `Shift+Arrows`) alongside row checkboxes, while intentionally disabling `Ctrl+A` / master "Select All" so an accidental shortcut can never target an entire drive.

---

## Keyboard & Mouse Reference

| Input | Action |
| :--- | :--- |
| `Click` (Tree or Treemap) | Select item and synchronize selection across Tree and Treemap |
| `Double-Click` (Treemap) | Zoom Treemap into the clicked directory subtree |
| `Ctrl + Click` | Toggle individual files or directories in multi-selection |
| `Shift + Click` / `Shift + Up/Down/PgUp/PgDn` | Select a contiguous range of rows |
| `Space` | Toggle checkboxes on all currently selected rows |
| `Del` | Move selected or checked items to the Windows Recycle Bin |
| `Shift + Del` | Permanently delete selected or checked items (with confirmation) |
| `Right-Click` | Open instant context menu + async folder actions flyout |

---

## CLI, Headless Automation & Extensibility

### Unattended CLI & Scheduled Auditing

`kWiz.exe` can be driven from PowerShell, Task Scheduler, or RMM tooling with silent system-tray progress and deterministic exit codes (`0` = success, `1` = runtime error, `2` = permission/access failure):

```powershell
# Open the GUI and immediately scan D:\
.\kWiz.exe --scan "D:\"

# Capture a silent background snapshot and flat CSV inventory for disk-growth tracking
$proc = Start-Process -FilePath .\kWiz.exe `
    -ArgumentList '--scan "C:\" --export-snapshot ".\snapshots\c-drive.json.gz" --export-csv ".\snapshots\c-drive.csv" --throttle Balanced --headless' `
    -Wait -PassThru
Write-Host "Completed with exit code: $($proc.ExitCode)"
```

| Flag / Environment Variable | Description |
| :--- | :--- |
| `--scan <DriveOrPath>` | Scan target drive, folder, or UNC path immediately on launch. |
| `--export-snapshot <Path.json.gz>` | Write a GZip-compressed JSON tree snapshot (loadable and diffable in `kWiz`). |
| `--export-csv <Path.csv>` | Export a flat RFC-4180 CSV inventory of files and folders. |
| `--throttle <Fast\|Balanced\|Low>` | Set I/O concurrency tier (also configurable via `KWIZ_SCAN_THROTTLE`). |
| `--headless` | Suppress the main window, display live progress in the system tray, and exit when done. |
| `--help` (`-h`, `/?`) | Print CLI usage summary. |

### `kWiz.Core` Library & Extension Hooks

The scanning engine, `.json.gz` snapshot/diff serializers, duplicate scanner, CLI parser, and WPF visualizations live in a standalone class library (`kWiz.Core`) with zero third-party NuGet dependencies. Developers embedding `kWiz.Core` in custom host applications can register custom valued CLI flags via `CommandLineOptions.Parse(args, registeredValuedExtensions)` and implement compile-time extension contracts:

- `IStorageActionProvider` — Custom file/folder remediation or archival actions
- `IScanProfileProvider` — Custom file-matching presets and automated selection rules
- `ITelemetrySink` — Structured scan and cleanup event reporting
- `IAuthGateProvider` — Session authorization hooks

---

## Building from Source

Requires the **.NET 8.0 SDK** on Windows (`net8.0-windows`):

```powershell
# Framework-dependent single-file build (~498 KB ./dist/kWiz.exe + ./dist/checksums.sha256)
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -StampVersion

# Self-contained zero-dependency win-x64 executable (portable USB / Winget / Scoop ready)
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -SelfContained -StampVersion

# Build both GitHub Release binaries side-by-side (kWiz-win-x64.exe + kWiz-win-x64-selfcontained.exe + checksums.sha256)
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -ReleaseAssets -StampVersion
```


### Under the Hood: Direct `$MFT` Pipeline in .NET 8

1. **Physical LCN Run Ordering:** Queries `FSCTL_GET_NTFS_VOLUME_DATA`, parses `$MFT` Record `0` (including resident and non-resident `$ATTRIBUTE_LIST` `0x20` extents via `FSCTL_GET_NTFS_FILE_RECORD`), coalesces contiguous clusters, and orders read chunks monotonically by physical `StartLcn` to eliminate backward disk seeks.
2. **Unbuffered Page-Aligned DMA:** Probes `StorageDeviceSeekPenaltyProperty` (`IOCTL_STORAGE_QUERY_PROPERTY`). On SSDs, dispatches parallel 4 KB-aligned `NativeMemory.AlignedAlloc` `FILE_FLAG_NO_BUFFERING` workers; on rotational HDDs, uses a single sequential `8 MB` DMA reader feeding multi-core record parsers.
3. **Lock-Free Paged Struct Table:** Decodes `$STANDARD_INFORMATION`, `$FILE_NAME`, `$DATA`, and `$REPARSE_POINT` attributes directly into a 64K-paged `RawMftEntry[][]` table with pre-counted directory `ChildCount` capacities and multi-core `ReadOnlySpan<char>` subtree rollups under .NET 8 Server GC + DATAS.

---

## License

Released under the [MIT License](./LICENSE).


