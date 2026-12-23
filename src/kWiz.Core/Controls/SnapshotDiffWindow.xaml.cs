using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using kWiz.Core.Formatting;
using kWiz.Core.Models;
using kWiz.Core.Serialization;
using kWiz.Core.Services;
using Microsoft.Win32;

namespace kWiz.Core.Controls;

public partial class SnapshotDiffWindow : Window
{
    private readonly ScanResult? _liveScan;
    private ScanResult? _snapshotA;
    private ScanResult? _snapshotB;
    private string _labelA = string.Empty;
    private string _labelB = string.Empty;
    private SnapshotDiffReport? _latestReport;

    public SnapshotDiffWindow(ScanResult? currentActiveTreemap)
    {
        _liveScan = currentActiveTreemap;
        InitializeComponent();

        bool hasLive = _liveScan is not null;
        UseLiveForAButton.Visibility = hasLive ? Visibility.Visible : Visibility.Collapsed;
        UseLiveForBButton.Visibility = hasLive ? Visibility.Visible : Visibility.Collapsed;

        // Preload current treemap into Snapshot B (Target) when present so comparing against an older snapshot takes 1 click
        if (_liveScan is not null)
        {
            _snapshotB = _liveScan;
            _labelB = FormatSnapshotSummary("[Current Live Treemap]", _liveScan);
            SnapshotBLabel.Text = _labelB;
            DiffStatusText.Text = "Current treemap preloaded as Target (B). Browse an older snapshot for Baseline (A), or load two saved snapshots.";
        }
    }

    private static string FormatSnapshotSummary(string sourceTag, ScanResult scan)
    {
        return $"{sourceTag} {scan.Metadata.TargetPath} — {ByteFormatter.FormatBytes(scan.Metadata.TotalBytes)} ({scan.Metadata.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm})";
    }

    private void UseLiveForA_Click(object sender, RoutedEventArgs e)
    {
        if (_liveScan is null) return;
        _snapshotA = _liveScan;
        _labelA = FormatSnapshotSummary("[Current Live Treemap]", _liveScan);
        SnapshotALabel.Text = _labelA;
    }

    private void UseLiveForB_Click(object sender, RoutedEventArgs e)
    {
        if (_liveScan is null) return;
        _snapshotB = _liveScan;
        _labelB = FormatSnapshotSummary("[Current Live Treemap]", _liveScan);
        SnapshotBLabel.Text = _labelB;
    }

    private async void BrowseSnapshotA_Click(object sender, RoutedEventArgs e)
    {
        var loaded = await PromptLoadSnapshotFileAsync("Select Baseline Snapshot A (.json.gz)");
        if (loaded is not null)
        {
            _snapshotA = loaded.Value.Scan;
            _labelA = FormatSnapshotSummary(Path.GetFileName(loaded.Value.FilePath), loaded.Value.Scan);
            SnapshotALabel.Text = _labelA;
        }
    }

    private async void BrowseSnapshotB_Click(object sender, RoutedEventArgs e)
    {
        var loaded = await PromptLoadSnapshotFileAsync("Select Target Snapshot B (.json.gz)");
        if (loaded is not null)
        {
            _snapshotB = loaded.Value.Scan;
            _labelB = FormatSnapshotSummary(Path.GetFileName(loaded.Value.FilePath), loaded.Value.Scan);
            SnapshotBLabel.Text = _labelB;
        }
    }

    private void SwapSnapshots_Click(object sender, RoutedEventArgs e)
    {
        (_snapshotA, _snapshotB) = (_snapshotB, _snapshotA);
        (_labelA, _labelB) = (_labelB, _labelA);

        SnapshotALabel.Text = string.IsNullOrEmpty(_labelA) ? "No snapshot selected." : _labelA;
        SnapshotBLabel.Text = string.IsNullOrEmpty(_labelB) ? "No snapshot selected." : _labelB;
    }

    private async System.Threading.Tasks.Task<(ScanResult Scan, string FilePath)?> PromptLoadSnapshotFileAsync(string title)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = "Compressed Snapshot (*.json.gz)|*.json.gz|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return null;
        }

        try
        {
            DiffStatusText.Text = $"Loading '{dlg.FileName}'...";
            ScanResult scan = await SnapshotSerializer.LoadSnapshotAsync(dlg.FileName);
            DiffStatusText.Text = $"Loaded '{Path.GetFileName(dlg.FileName)}'.";
            return (scan, dlg.FileName);
        }
        catch (Exception ex)
        {
            DiffStatusText.Text = "Failed to load snapshot.";
            MessageBox.Show(this, ex.Message, "Snapshot Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
    }

    private async void CompareNow_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshotA is null || _snapshotB is null)
        {
            MessageBox.Show(
                this,
                "Please select both Baseline Snapshot (A) and Target Snapshot (B) before comparing.",
                "Snapshot Comparison",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        CompareNowButton.IsEnabled = false;
        DiffStatusText.Text = "Analyzing directory and file deltas...";

        try
        {
            SnapshotDiffReport report = await SnapshotDiffEngine.CompareAsync(_snapshotA, _snapshotB);
            _latestReport = report;

            FormattedReportTextBox.Text = report.FormattedReportText;
            ChangedDirsListView.ItemsSource = report.ChangedDirectories;
            ChangedFilesListView.ItemsSource = report.ChangedFiles;
            UnchangedDirsListView.ItemsSource = report.UnchangedTopDirectories;
            UnchangedSecondaryExpander.Header =
                $"Secondary: Unchanged Content ({ByteFormatter.FormatBytes(report.UnchangedBytes)} across {report.UnchangedFileCount:N0} unchanged files)";

            string sign = report.NetDeltaBytes >= 0 ? "+" : "";
            KpiSummaryText.Text =
                $"Net Storage Change: {sign}{ByteFormatter.FormatBytes(report.NetDeltaBytes)}   |   " +
                $"+{report.TotalAddedFiles:N0} Added (+{ByteFormatter.FormatBytes(report.TotalAddedBytes)})   |   " +
                $"~{report.TotalModifiedFiles:N0} Modified ({(report.TotalModifiedNetBytes >= 0 ? "+" : "")}{ByteFormatter.FormatBytes(report.TotalModifiedNetBytes)})   |   " +
                $"-{report.TotalRemovedFiles:N0} Deleted (-{ByteFormatter.FormatBytes(report.TotalRemovedBytes)})   |   " +
                $"Unchanged: {ByteFormatter.FormatBytes(report.UnchangedBytes)}";
            KpiSummaryStrip.Visibility = Visibility.Visible;

            CopyReportButton.IsEnabled = true;
            SaveReportButton.IsEnabled = true;
            PrintReportButton.IsEnabled = true;
            DiffStatusText.Text = $"Comparison complete — {report.ChangedDirectories.Count:N0} changed directories, {report.ChangedFiles.Count:N0} changed files.";
        }
        catch (Exception ex)
        {
            DiffStatusText.Text = $"Comparison failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Snapshot Diff Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            CompareNowButton.IsEnabled = true;
        }
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (_latestReport is null) return;
        bool ok = SafeClipboardService.TryCopyText(_latestReport.FormattedReportText);
        DiffStatusText.Text = ok ? "Copied formatted diff report to clipboard." : "Clipboard was busy; please try again.";
    }

    private void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        if (_latestReport is null) return;

        var dlg = new SaveFileDialog
        {
            Title = "Save Snapshot Comparison Report",
            Filter = "Text Report (*.txt)|*.txt|Markdown Report (*.md)|*.md",
            FileName = $"kwiz_snapshot_diff_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };

        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, _latestReport.FormattedReportText, Encoding.UTF8);
            DiffStatusText.Text = $"Saved report to '{dlg.FileName}'.";
        }
    }

    private void PrintReport_Click(object sender, RoutedEventArgs e)
    {
        if (_latestReport is null) return;

        var printDlg = new PrintDialog();
        if (printDlg.ShowDialog() == true)
        {
            var doc = new FlowDocument(new Paragraph(new Run(_latestReport.FormattedReportText)))
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9.5,
                PagePadding = new Thickness(36),
                ColumnWidth = double.PositiveInfinity
            };

            IDocumentPaginatorSource paginator = doc;
            printDlg.PrintDocument(paginator.DocumentPaginator, "kWiz Snapshot Diff Report");
            DiffStatusText.Text = "Sent Snapshot Diff Report to printer.";
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
