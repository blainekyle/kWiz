using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using kWiz.Core.Formatting;
using kWiz.Core.Models;

namespace kWiz.Core.Services;

/// <summary>
/// Opens the native Windows Shell Properties sheet (General / Security / Details / Previous Versions)
/// for live local files and directories, with an automatic fallback dark summary dialog for offline snapshots.
/// </summary>
public static class PropertiesLauncherService
{
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpFile;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO lpExecInfo);

    public static void ShowProperties(FileNode? node, Window? ownerWindow = null)
    {
        if (node is null)
        {
            return;
        }

        string fullPath = node.FullPath;
        if (!string.IsNullOrWhiteSpace(fullPath) && (File.Exists(fullPath) || Directory.Exists(fullPath)))
        {
            try
            {
                IntPtr hwnd = ownerWindow is not null
                    ? new WindowInteropHelper(ownerWindow).Handle
                    : IntPtr.Zero;

                var info = new SHELLEXECUTEINFO
                {
                    cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                    fMask = SEE_MASK_INVOKEIDLIST,
                    hwnd = hwnd,
                    lpVerb = "properties",
                    lpFile = fullPath,
                    nShow = SW_SHOW
                };

                if (ShellExecuteExW(ref info))
                {
                    return;
                }
            }
            catch
            {
                // Fall back to built-in summary window below.
            }
        }

        ShowBuiltInPropertiesDialog(node, ownerWindow);
    }

    private static void ShowBuiltInPropertiesDialog(FileNode node, Window? ownerWindow)
    {
        var win = new Window
        {
            Title = $"Properties — {node.Name}",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = ownerWindow is not null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            Owner = ownerWindow,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252))
        };

        var stack = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        stack.Children.Add(new TextBlock
        {
            Text = node.Name,
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 12)
        });

        AddPropRow(stack, "Full Path:", node.FullPath);
        AddPropRow(stack, "Type:", node.IsDirectory ? "Directory" : $"File ({node.Extension})");
        AddPropRow(stack, "Logical Size:", $"{ByteFormatter.FormatBytes(node.SizeBytes)} ({node.SizeBytes:N0} bytes)");
        AddPropRow(stack, "Allocated Size:", $"{ByteFormatter.FormatBytes(node.AllocatedBytes)} ({node.AllocatedBytes:N0} bytes)");
        AddPropRow(stack, "Share of Parent:", $"{node.PercentOfParent:F2}%");

        if (node.IsDirectory)
        {
            AddPropRow(stack, "Contents:", $"{node.FileCount:N0} files, {node.DirectoryCount:N0} subfolders");
        }

        string modStr = node.LastModifiedUtc == default
            ? "N/A"
            : $"{node.LastModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} (Local) / {node.LastModifiedUtc:yyyy-MM-dd HH:mm:ss} UTC";
        AddPropRow(stack, "Last Modified:", modStr);
        AddPropRow(stack, "Attributes:", node.Attributes.ToString());

        var closeBtn = new Button
        {
            Content = "Close",
            Width = 90,
            Height = 30,
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Color.FromRgb(2, 132, 199)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            BorderThickness = new Thickness(1),
            IsDefault = true,
            IsCancel = true
        };
        closeBtn.Click += (_, _) => win.Close();
        stack.Children.Add(closeBtn);

        win.Content = stack;
        win.ShowDialog();
    }

    private static void AddPropRow(StackPanel container, string label, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lbl = new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            FontSize = 12
        };
        Grid.SetColumn(lbl, 0);

        var val = new TextBlock
        {
            Text = value,
            Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(val, 1);

        grid.Children.Add(lbl);
        grid.Children.Add(val);
        container.Children.Add(grid);
    }
}
