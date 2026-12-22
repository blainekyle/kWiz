using System;
using System.Collections.Specialized;
using System.Threading;
using kWiz.Core.Models;
using WinForms = System.Windows.Forms;

namespace kWiz.Core.Services;

/// <summary>
/// Crash-proof Windows Clipboard helper with automatic retry/backoff against
/// transient CLIPBRD_E_CANT_OPEN (0x800401D0) locks held by Clipboard History, RDP, or Explorer.
/// </summary>
public static class SafeClipboardService
{
    public static bool TryCopyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            // WinForms Clipboard.SetDataObject includes built-in OLE OpenClipboard retry/delay loop
            WinForms.Clipboard.SetDataObject(text, copy: true, retryTimes: 12, retryDelay: 25);
            return true;
        }
        catch
        {
            // Fallback manual retry loop
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    Thread.Sleep(25 * (attempt + 1));
                    System.Windows.Clipboard.SetDataObject(text, copy: false);
                    return true;
                }
                catch
                {
                    // Continue retrying
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Copies both the CF_HDROP file drop entry and plain Unicode path text to the clipboard
    /// with zero blocking disk I/O so it can be pasted into Explorer or text editors/terminals.
    /// </summary>
    public static bool TryCopyNode(FileNode? node)
    {
        if (node is null)
        {
            return false;
        }

        string fullPath = node.FullPath;
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        try
        {
            var dataObj = new WinForms.DataObject();
            var dropList = new StringCollection { fullPath };
            dataObj.SetFileDropList(dropList);
            dataObj.SetText(fullPath, WinForms.TextDataFormat.UnicodeText);

            WinForms.Clipboard.SetDataObject(dataObj, copy: true, retryTimes: 12, retryDelay: 25);
            return true;
        }
        catch
        {
            return TryCopyText(fullPath);
        }
    }
}
