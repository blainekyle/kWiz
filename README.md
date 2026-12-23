# kWiz — High-Speed Windows Disk Space & `$MFT` Analyzer

**`kWiz`** is an open-source, zero-bloat Windows disk space analyzer, duplicate finder, and storage snapshot diff utility written in C# / .NET 8 (WPF).

By reading the NTFS Master File Table (`$MFT`) directly via multi-handle page-aligned unbuffered DMA (`FILE_FLAG_NO_BUFFERING`) and assembling the hierarchy in a lock-free paged struct table, `kWiz` scans multi-terabyte volumes in seconds—matching native C++/Delphi `$MFT` analyzers while adding rich cloud/reparse filtering, fast cascade duplicate detection, and historical snapshot diffing.

---

## Why kWiz?

| Capability | Details |
| :--- | :--- |
| **Raw NTFS `$MFT` DMA Speed** | Scans an ~894 GB populated 1 TB NTFS `C:` drive in **19.29s** (vs. WizTree's **19.42s** on the same hardware). Uses physical LCN run sorting, resident & non-resident `$ATTRIBUTE_LIST` decoding, and multi-core `ReadOnlySpan<char>` aggregation. |
| **Automatic Universal Fallback** | Silently switches to a parallelized Win32 `EnumerationOptions` scanner when running unelevated or analyzing SMB/UNC network shares, FAT32, exFAT, and ReFS volumes. |
| **Zero-Waste Custom Chrome** | Replaces the stock OS titlebar with a unified single-row dark matte header that wraps cleanly at narrow half-screen snap widths and eliminates glossy Aero/Vista row gradients in favor of high-contrast single-color selection. |
| **4-Stage Fast Duplicate Scanner** | One-click toolbar scan (`Size -> 8 KB Edge Fingerprint -> 16 KB Midpoint Sample -> Full SHA-256`) switches directly into a **Paired Duplicates-Only View** ordered largest-to-smallest with full parent directories side-by-side. Never hydrates cloud-only placeholders. |
| **Snapshot Camera & Diff Reports** | Save compressed `.json.gz` volume snapshots and compare any two snapshots (or an older snapshot against your live treemap) to report **which directories and files changed, when, by whom, and how**, with unchanged content tucked into a secondary appendix. |
| **Eye-Menu View & Filter Engine** | Toggle visibility of **Hydrated Cloud Files**, **Dehydrated Cloud Files**, **Protected System Files**, **Registered App Directories** (`Program Files`, `AppData`, Registry `App Paths`), **System/User `PATH` Directories**, **Hidden Items**, **NTFS Junctions**, **Symlinks**, and **Locked/Unenumerated Items**. |
| **Snappy Zero-I/O Context Menu** | Right-click any row or Treemap tile for an instant universal menu (`Copy`, `Copy Path`, `Properties`) with an asynchronous hourglass-indicated **Folder Options** flyout (`Explorer`, `Windows Terminal / PowerShell`, `Treemap Zoom`, `Subtree Scan/CSV`, `Recycle`, `Delete`) that auto-expands the moment background probing completes. |

---

## Architecture Highlights

```text
kWiz/
├── src/
│   ├── kWiz.Core/                  # Reusable scanning engine, serializers, services & WPF controls
│   │   ├── Scanning/
│   │   │   ├── NtfsMftScanner.cs           # Direct $MFT DMA reader, USA fixups, $REPARSE_POINT & $DATA parser
│   │   │   ├── Win32FallbackScanner.cs     # Multi-threaded Win32 fallback with reparse-loop protection
│   │   │   ├── FastDuplicateScanner.cs     # 4-stage cascade duplicate engine (SHA-256 verified)
│   │   │   └── DiskScannerService.cs       # Automatic $MFT -> Win32 orchestrator
│   │   ├── Serialization/
│   │   │   ├── TreeAggregator.cs           # Depth-balanced multi-core rollup & SpanExtensionTable
│   │   │   ├── SnapshotSerializer.cs       # GZip JSON (.json.gz) snapshots & RFC-4180 CSV exporter
│   │   │   └── SnapshotDiffEngine.cs       # Directory/file change attribution (what, when, by whom, how)
│   │   ├── Controls/                       # TreemapControl, DirectoryTreeGridControl, SnapshotDiffWindow, etc.
│   │   ├── Services/                       # TrayProgressService, SafeClipboardService, NodeFilterClassifier
│   │   └── Extensibility/                  # IStorageActionProvider, IScanProfileProvider, IAuthGateProvider
│   └── kWiz/                       # Standalone Windows desktop executable & headless CLI runner
└── scripts/
    └── build-pack.ps1              # Single-file win-x64 packager & SHA-256 manifest generator
```

### How the `$MFT` Pipeline Works
1. **Runlist Extraction & Physical LCN Ordering:** Queries `FSCTL_GET_NTFS_VOLUME_DATA`, reads `$MFT` Record `0` (plus any extension records referenced by resident or non-resident `$ATTRIBUTE_LIST` `0x20` attributes via `FSCTL_GET_NTFS_FILE_RECORD`), clamps extents to `MftValidDataLength`, coalesces contiguous clusters, and sorts read chunks monotonically by physical `StartLcn` to eliminate backward disk seeks.
2. **Adaptive SSD vs. Rotational HDD DMA:** Queries `IOCTL_STORAGE_QUERY_PROPERTY` (`StorageDeviceSeekPenaltyProperty`). On NVMe/SATA SSDs, dispatches parallel 4 KB-aligned `NativeMemory.AlignedAlloc` `FILE_FLAG_NO_BUFFERING` DMA workers; on rotational HDDs, runs a dedicated sequential `8 MB` DMA ring-buffer reader feeding multi-core parser threads.
3. **Zero-Dictionary 64K-Paged Struct Store:** Parses `$STANDARD_INFORMATION` (`0x10`), `$FILE_NAME` (`0x30`), `$DATA` (`0x80`), and `$REPARSE_POINT` (`0xC0`) directly into a lock-free `RawMftEntry[][]` struct table (`idx >> 16`, `idx & 0xFFFF`), pre-counting exact directory `ChildCount` capacities before parallel `FileNode` allocation under .NET 8 Server GC + DATAS (`GarbageCollectionAdaptationMode`).

---

## Interactive Controls & Keyboard Shortcuts

- **Multi-Selection (`DirectoryTreeGridControl`):**
  - `Click` — Select single item and highlight in Treemap.
  - `Ctrl + Click` — Toggle individual files or folders in selection.
  - `Shift + Click` / `Shift + Up/Down/PageUp/PageDown` — Extend contiguous range selection.
  - `Space` — Toggle checkboxes across all currently highlighted rows (`Ctrl + A` select-all is intentionally disabled to prevent accidental whole-volume destructive actions).
  - `Del` — Move selected/checked items to the Windows Recycle Bin.
  - `Shift + Del` — Permanently delete selected/checked items (with confirmation).
- **Squarified Treemap (`TreemapControl`):**
  - `Click` — Reveal and scroll to file/folder in TreeGrid.
  - `Double-Click` — Zoom Treemap into directory subtree (**Zoom Out** / **Reset Zoom** via header bar or right-click **Folder Options**).
  - `Right-Click` — Open instant universal context menu.
- **In-Place Subfolder Cleanup:**
  - Moving items to the Windows Recycle Bin or permanently deleting subfolders updates ancestor sizes and `% of Parent` bars **in place** without collapsing expanded parent directories, losing your scroll position, or resetting Treemap zoom.
  - Check **`Run in Background (System Tray)`** before starting large cleanups to offload the job to a live progress tray icon with `%`, `MB/s`, `ETA`, and completion notifications.

---

## Command-Line & Headless Mode

`kWiz.exe` supports unattended CLI automation with silent System Tray progress and standard exit codes (`0` = success, `1` = runtime error, `2` = permission failure):

```powershell
# Launch GUI and immediately scan D:\
.\kWiz.exe --scan "D:\"

# Run silently in the system tray, export a compressed snapshot and CSV inventory, and capture exit code
$proc = Start-Process -FilePath .\kWiz.exe `
    -ArgumentList '--scan "C:\" --export-snapshot ".\drive_snapshot.json.gz" --export-csv ".\inventory.csv" --throttle Balanced --headless' `
    -Wait -PassThru
Write-Host "Exit code: $($proc.ExitCode)"
```

| Flag / Environment Variable | Description |
| :--- | :--- |
| `--scan <DriveOrPath>` | Scan target volume or directory immediately on startup. |
| `--export-snapshot <Path.json.gz>` | Write GZip-compressed JSON tree snapshot (loadable and diffable in `kWiz`). |
| `--export-csv <Path.csv>` | Export flat RFC-4180 CSV file and folder inventory. |
| `--throttle <Fast\|Balanced\|Low>` | Control I/O concurrency and disk pacing (also settable via `KWIZ_SCAN_THROTTLE`). |
| `--headless` | Suppress the main window, report live progress in the system tray, and exit on completion. |
| `--help` | Print CLI usage summary. |

---

## Building & Portable Packaging

Requires the **.NET 8.0 SDK** on Windows (`net8.0-windows`, zero external NuGet dependencies):

```powershell
# Lightweight framework-dependent single-file executable (./dist/kWiz.exe + ./dist/checksums.sha256)
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -StampVersion

# Zero-dependency self-contained single-file win-x64 executable (ready for portable USB / Winget / Scoop)
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -SelfContained -StampVersion
```

`scripts/build-pack.ps1` automatically outputs `checksums.sha256` alongside `kWiz.exe` in `./dist` to streamline release verification and package manager manifest publishing.
