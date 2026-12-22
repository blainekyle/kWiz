using System;
using System.Windows;
using System.Windows.Controls;
using kWiz.Core.Models;

namespace kWiz.Core.Controls;

public partial class ScanThrottleControl : UserControl
{
    public static readonly DependencyProperty SelectedThrottleProperty =
        DependencyProperty.Register(
            nameof(SelectedThrottle),
            typeof(ScanThrottleMode),
            typeof(ScanThrottleControl),
            new FrameworkPropertyMetadata(
                ScanThrottleMode.Fast,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnSelectedThrottleChanged));

    private bool _updatingUi;

    public ScanThrottleControl()
    {
        InitializeComponent();
        SyncComboToProperty();
    }

    public ScanThrottleMode SelectedThrottle
    {
        get => (ScanThrottleMode)GetValue(SelectedThrottleProperty);
        set => SetValue(SelectedThrottleProperty, value);
    }

    private static void OnSelectedThrottleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScanThrottleControl ctrl)
        {
            ctrl.SyncComboToProperty();
        }
    }

    private void SyncComboToProperty()
    {
        _updatingUi = true;
        try
        {
            ThrottleCombo.SelectedIndex = SelectedThrottle switch
            {
                ScanThrottleMode.Fast => 0,
                ScanThrottleMode.Balanced => 1,
                ScanThrottleMode.Low => 2,
                _ => 0
            };
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void ThrottleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || ThrottleCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        if (item.Tag is string tag && Enum.TryParse(tag, out ScanThrottleMode mode))
        {
            SelectedThrottle = mode;
        }
    }
}
