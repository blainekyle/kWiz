using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using kWiz.Core.Formatting;

namespace kWiz.Core.Services;

public enum TrayBalloonLevel
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Manages a Windows System Tray NotifyIcon with dynamic progress rendering,
/// live MB/s and ETA tooltip updates, and completion balloon notifications.
/// </summary>
public sealed class TrayProgressService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly string _appTitle;
    private NotifyIcon? _notifyIcon;
    private Icon? _currentCustomIcon;
    private IntPtr _currentHIcon = IntPtr.Zero;
    private bool _disposed;

    public event EventHandler? RestoreRequested;
    public event EventHandler? ExitRequested;

    public TrayProgressService(string appTitle = "kWiz")
    {
        _appTitle = string.IsNullOrWhiteSpace(appTitle) ? "kWiz" : appTitle;
    }

    public bool IsVisible => _notifyIcon?.Visible == true;

    public void Show(string initialStatus = "Ready")
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            EnsureInitialized();
            if (_notifyIcon is not null)
            {
                SetSafeTooltip($"{_appTitle} - {initialStatus}");
                RenderIcon(null);
                _notifyIcon.Visible = true;
            }
        }
        catch
        {
            // Gracefully tolerate non-interactive Session 0 headless execution where Explorer tray is absent.
        }
    }

    public void Hide()
    {
        if (_notifyIcon is not null)
        {
            try
            {
                _notifyIcon.Visible = false;
            }
            catch
            {
                // Ignore shell handle teardown errors.
            }
        }
    }

    public void UpdateProgress(
        double? percent,
        string phaseLabel,
        double? bytesPerSecond = null,
        TimeSpan? eta = null)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            EnsureInitialized();
            if (_notifyIcon is null)
            {
                return;
            }

            if (!_notifyIcon.Visible)
            {
                _notifyIcon.Visible = true;
            }

            string pctPart = percent.HasValue ? $"{Math.Clamp(percent.Value, 0, 100):F0}%" : "...";
            string speedPart = bytesPerSecond.HasValue && bytesPerSecond.Value > 0
                ? $" {ByteFormatter.FormatSpeed(bytesPerSecond.Value)}"
                : string.Empty;
            string etaPart = eta.HasValue && eta.Value > TimeSpan.Zero
                ? $" ETA {ByteFormatter.FormatEta(eta)}"
                : string.Empty;

            // NotifyIcon.Text enforces a 63-character limit on legacy WinForms setter
            string concise = $"{_appTitle}: {pctPart}{speedPart}{etaPart} ({phaseLabel})";
            SetSafeTooltip(concise);
            RenderIcon(percent);
        }
        catch
        {
            // Tolerate Session 0 or explorer restart.
        }
    }

    public void ShowBalloon(
        string title,
        string message,
        TrayBalloonLevel level = TrayBalloonLevel.Info,
        int timeoutMs = 4000)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            EnsureInitialized();
            if (_notifyIcon is null)
            {
                return;
            }

            if (!_notifyIcon.Visible)
            {
                _notifyIcon.Visible = true;
            }

            ToolTipIcon icon = level switch
            {
                TrayBalloonLevel.Warning => ToolTipIcon.Warning,
                TrayBalloonLevel.Error => ToolTipIcon.Error,
                _ => ToolTipIcon.Info
            };

            string safeTitle = string.IsNullOrWhiteSpace(title) ? _appTitle : title;
            string safeBody = string.IsNullOrWhiteSpace(message) ? "Operation complete." : message;
            _notifyIcon.ShowBalloonTip(timeoutMs, safeTitle, safeBody, icon);
        }
        catch
        {
            // Ignore shell notification failures in non-interactive sessions.
        }
    }

    private void EnsureInitialized()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        var menu = new ContextMenuStrip();
        var restoreItem = new ToolStripMenuItem("Open / Restore Window");
        restoreItem.Click += (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        menu.Items.Add(restoreItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Icon = SystemIcons.Application,
            Visible = false
        };

        _notifyIcon.DoubleClick += (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty);
        _notifyIcon.BalloonTipClicked += (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SetSafeTooltip(string text)
    {
        if (_notifyIcon is null)
        {
            return;
        }

        if (text.Length > 62)
        {
            text = text.Substring(0, 59) + "...";
        }

        _notifyIcon.Text = text;
    }

    private void RenderIcon(double? percent)
    {
        if (_notifyIcon is null)
        {
            return;
        }

        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(245, 15, 23, 42));
            g.FillEllipse(bgBrush, 1, 1, 29, 29);

            using var trackPen = new Pen(Color.FromArgb(180, 51, 65, 85), 3.5f);
            g.DrawEllipse(trackPen, 3, 3, 25, 25);

            if (percent.HasValue)
            {
                float clamped = (float)Math.Clamp(percent.Value, 0.0, 100.0);
                float sweep = clamped / 100f * 360f;
                Color arcColor = clamped >= 99.5f
                    ? Color.FromArgb(34, 197, 94)
                    : Color.FromArgb(56, 189, 248);

                using var progressPen = new Pen(arcColor, 3.5f);
                g.DrawArc(progressPen, 3, 3, 25, 25, -90f, sweep);

                string label = clamped >= 100f ? "OK" : $"{(int)Math.Round(clamped)}";
                using var font = new Font("Segoe UI", label.Length > 2 ? 7.5f : 8.5f, FontStyle.Bold, GraphicsUnit.Point);
                using var textBrush = new SolidBrush(Color.White);
                SizeF size = g.MeasureString(label, font);
                g.DrawString(label, font, textBrush, (32 - size.Width) / 2f, (32 - size.Height) / 2f);
            }
            else
            {
                using var accentPen = new Pen(Color.FromArgb(56, 189, 248), 2.2f);
                g.DrawEllipse(accentPen, 3, 3, 25, 25);

                // Draw the geometric kWiz treemap-K brand mark centered inside the 32x32 tray badge
                DrawBrandMark(g, new RectangleF(8.5f, 7.5f, 15.0f, 16.8f), Color.FromArgb(56, 189, 248));
            }
        }

        IntPtr newHIcon = bmp.GetHicon();
        var newIcon = Icon.FromHandle(newHIcon);
        _notifyIcon.Icon = newIcon;

        ReleasePreviousIcon();
        _currentCustomIcon = newIcon;
        _currentHIcon = newHIcon;
    }

    private static void DrawBrandMark(Graphics g, RectangleF bounds, Color color)
    {
        const float svgW = 838.5f;
        const float svgH = 937.22f;
        float scale = Math.Min(bounds.Width / svgW, bounds.Height / svgH);
        float ox = bounds.X + (bounds.Width - svgW * scale) * 0.5f;
        float oy = bounds.Y + (bounds.Height - svgH * scale) * 0.5f;

        PointF Pt(float x, float y) => new(ox + x * scale, oy + y * scale);

        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, new[]
        {
            Pt(289.3f, 329.03f), Pt(586.08f, 56.69f), Pt(205.68f, 56.69f), Pt(205.68f, 252.3f)
        });
        g.FillPolygon(brush, new[]
        {
            Pt(838.5f, 241.44f), Pt(688.96f, 241.44f), Pt(587.66f, 334.4f),
            Pt(587.66f, 602.82f), Pt(688.29f, 695.16f), Pt(838.5f, 695.16f)
        });
        g.FillPolygon(brush, new[]
        {
            Pt(384.78f, 241.44f), Pt(384.78f, 606.35f), Pt(587.66f, 606.35f), Pt(587.66f, 602.82f),
            Pt(441.4f, 468.61f), Pt(587.66f, 334.4f), Pt(587.66f, 241.44f)
        });
        g.FillPolygon(brush, new[]
        {
            Pt(587.66f, 241.44f), Pt(688.96f, 241.44f), Pt(786.92f, 151.55f),
            Pt(647.86f, 0f), Pt(586.08f, 56.69f), Pt(587.66f, 56.69f)
        });
        g.FillPolygon(brush, new[]
        {
            Pt(384.78f, 606.35f), Pt(38f, 606.35f), Pt(38f, 56.69f), Pt(205.68f, 56.69f),
            Pt(205.68f, 15.19f), Pt(0f, 15.19f), Pt(0f, 911.78f), Pt(205.68f, 911.78f),
            Pt(205.68f, 684.91f), Pt(289.3f, 608.19f), Pt(647.86f, 937.22f), Pt(786.92f, 785.67f),
            Pt(688.29f, 695.16f), Pt(384.78f, 695.16f)
        });
    }

    private void ReleasePreviousIcon()
    {
        if (_currentCustomIcon is not null)
        {
            _currentCustomIcon.Dispose();
            _currentCustomIcon = null;
        }

        if (_currentHIcon != IntPtr.Zero)
        {
            DestroyIcon(_currentHIcon);
            _currentHIcon = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_notifyIcon is not null)
        {
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.ContextMenuStrip?.Dispose();
                _notifyIcon.Dispose();
            }
            catch
            {
                // Ignore shutdown cleanup errors.
            }

            _notifyIcon = null;
        }

        ReleasePreviousIcon();
    }
}
