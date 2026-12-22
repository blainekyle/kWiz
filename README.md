# kWiz — High-Speed Windows Disk Space Analyzer

`kWiz` is a fast, zero-bloat Windows desktop disk space analyzer built on C# / .NET 8 (WPF).

## Key Features

- **Direct NTFS `$MFT` Engine:** Reads Master File Table (`$MFT`) records and non-resident data runs directly from the raw volume handle (`CreateFileW` + `FSCTL_GET_NTFS_VOLUME_DATA`) when running elevated with `SeManageVolumePrivilege`.
- **Automatic Multi-Threaded Fallback:** Silently falls back to a parallelized `EnumerationOptions` scanner when running without elevation or on SMB/UNC, FAT32, exFAT, and ReFS drives.
- **Synchronized WPF Visualizations (`kWiz.Core`):**
  - Custom hardware-accelerated **Squarified Treemap** with folder drill-down zoom and extension highlighting.
  - Virtualized **Directory TreeGrid** supporting hundreds of thousands of rows with inline `% of Parent` bars.
  - **File Extension Breakdown** panel with synchronized color swatches.
  - **I/O Throttle Modes:** `Fast`, `Balanced`, and `Low` (configurable via UI, `--throttle`, or `KWIZ_SCAN_THROTTLE`).
- **Snapshots & Exports:** GZip-compressed JSON tree snapshots (`drive_snapshot.json.gz`) and flat RFC-4180 CSV inventories.
- **System Tray Offload & Headless CLI:** Offload long Recycle Bin or deletion jobs to the system tray with live `%`, `MB/s`, and `ETA` readouts, or automate headless scans from scripts.

## Repository Structure

- `src/kWiz.Core` — Reusable scanning engine, `FileNode` model, snapshot/CSV serializers, `TrayProgressService`, extensibility interfaces (`IStorageActionProvider`, `IScanProfileProvider`, `ITelemetrySink`, `IAuthGateProvider`), and WPF controls.
- `src/kWiz` — Standalone Windows desktop application and CLI runner.
- `scripts/build-pack.ps1` — Single-file packaging and SHA-256 checksum generator.

## CLI Usage

```powershell
# Interactive GUI with immediate scan on startup
.\kWiz.exe --scan "C:\"

# Headless scan with snapshot + CSV export (use Start-Process -Wait from PowerShell for WinExe exit code capture)
$p = Start-Process -FilePath .\kWiz.exe -ArgumentList '--scan "C:\Temp" --export-snapshot ".\drive_snapshot.json.gz" --export-csv ".\inventory.csv" --headless' -Wait -PassThru
Write-Host "Exit code: $($p.ExitCode)"
```

## Building & Packaging

```powershell
# Framework-dependent lightweight single-file build
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -StampVersion

# Zero-dependency self-contained win-x64 portable executable
pwsh -File .\scripts\build-pack.ps1 -Configuration Release -SelfContained -StampVersion
```
