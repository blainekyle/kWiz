using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using kWiz.Core.Formatting;
using kWiz.Core.Models;

namespace kWiz.Core.Controls;

public sealed class ExtensionRowViewModel
{
    public ExtensionRowViewModel(ExtensionStat stat)
    {
        Extension = stat.Extension;
        SizeText = ByteFormatter.FormatBytes(stat.TotalBytes);
        CountText = $"{stat.FileCount:N0}";
        PercentText = $"{stat.PercentOfTotal:F1}%";
        BarWidth = Math.Clamp(stat.PercentOfTotal / 100.0 * 80.0, 0.0, 80.0);

        var brush = new SolidColorBrush(ExtensionColorPalette.GetColor(stat.Extension));
        brush.Freeze();
        SwatchBrush = brush;
    }

    public string Extension { get; }
    public string SizeText { get; }
    public string CountText { get; }
    public string PercentText { get; }
    public double BarWidth { get; }
    public Brush SwatchBrush { get; }
}

public partial class ExtensionBreakdownControl : UserControl
{
    public event EventHandler<string?>? SelectedExtensionChanged;

    public ExtensionBreakdownControl()
    {
        InitializeComponent();
    }

    public void SetStats(IReadOnlyList<ExtensionStat>? stats)
    {
        ClearFilterButton.Visibility = Visibility.Collapsed;
        if (stats is null)
        {
            ExtListView.ItemsSource = null;
            return;
        }

        ExtListView.ItemsSource = stats.Select(s => new ExtensionRowViewModel(s)).ToList();
    }

    private void ExtListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ExtListView.SelectedItem is ExtensionRowViewModel vm)
        {
            ClearFilterButton.Visibility = Visibility.Visible;
            SelectedExtensionChanged?.Invoke(this, vm.Extension);
        }
        else
        {
            ClearFilterButton.Visibility = Visibility.Collapsed;
            SelectedExtensionChanged?.Invoke(this, null);
        }
    }

    private void ClearFilterButton_Click(object sender, RoutedEventArgs e)
    {
        ExtListView.SelectedItem = null;
    }
}
