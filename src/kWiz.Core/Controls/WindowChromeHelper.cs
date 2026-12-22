using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace kWiz.Core.Controls;

/// <summary>
/// Configures custom WPF WindowChrome with native Aero Snap, DWM shadow, dynamic CaptionHeight
/// synchronization, and DPI-accurate maximized frame padding so controls never clip off-screen.
/// </summary>
public static class WindowChromeHelper
{
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;

    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M 2.5,0.5 H 9.5 V 7.5 H 7.5 M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z");

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    static WindowChromeHelper()
    {
        MaximizeGeometry.Freeze();
        RestoreGeometry.Freeze();
    }

    public static void Attach(
        Window window,
        Border outerRootBorder,
        FrameworkElement titleBarRegion,
        Path? maximizeGlyphPath = null,
        Button? maximizeButton = null)
    {
        var chrome = new WindowChrome
        {
            CaptionHeight = 40,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        };

        WindowChrome.SetWindowChrome(window, chrome);

        void SyncChromeMetrics()
        {
            bool isMax = window.WindowState == WindowState.Maximized;
            if (isMax)
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(window);
                int padPxX = GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
                int padPxY = GetSystemMetrics(SM_CYSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);

                double padDipX = Math.Max(6.0, padPxX / Math.Max(0.5, dpi.DpiScaleX));
                double padDipY = Math.Max(6.0, padPxY / Math.Max(0.5, dpi.DpiScaleY));

                outerRootBorder.Padding = new Thickness(padDipX, padDipY, padDipX, padDipY);
                outerRootBorder.BorderThickness = new Thickness(0);
            }
            else
            {
                outerRootBorder.Padding = new Thickness(0);
                outerRootBorder.BorderThickness = new Thickness(1);
            }

            double barHeight = titleBarRegion.ActualHeight;
            if (barHeight > 0)
            {
                // Subtract top resize border in Normal state so top-edge vertical resize cursor remains reachable
                chrome.CaptionHeight = Math.Max(28.0, isMax ? barHeight : Math.Max(28.0, barHeight - 5.0));
            }

            if (maximizeGlyphPath is not null)
            {
                maximizeGlyphPath.Data = isMax ? RestoreGeometry : MaximizeGeometry;
            }

            if (maximizeButton is not null)
            {
                maximizeButton.ToolTip = isMax ? "Restore Down" : "Maximize";
            }
        }

        window.StateChanged += (_, _) => SyncChromeMetrics();
        window.Loaded += (_, _) => SyncChromeMetrics();
        titleBarRegion.SizeChanged += (_, _) => SyncChromeMetrics();
    }

    public static void ToggleMaximize(Window window)
    {
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }
}
