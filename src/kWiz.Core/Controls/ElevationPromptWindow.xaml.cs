using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Windows;

namespace kWiz.Core.Controls;

public enum ElevationPromptOutcome
{
    Cancelled = 0,
    RelaunchedElevated = 1,
    ContinueFallback = 2
}

public partial class ElevationPromptWindow : Window
{
    private readonly string[] _forwardArgs;

    public ElevationPromptWindow(string appName, string[] forwardArgs, string? alternateButtonText = null)
    {
        _forwardArgs = forwardArgs ?? Array.Empty<string>();
        InitializeComponent();

        Title = $"{appName} — Administrator Privileges Recommended";
        HeaderTextBlock.Text = $"Launch {appName} as Administrator?";

        if (!string.IsNullOrWhiteSpace(alternateButtonText))
        {
            FallbackButton.Content = alternateButtonText;
        }

        Loaded += (_, _) => RelaunchAdminButton.Focus();
    }

    public ElevationPromptOutcome Outcome { get; private set; } = ElevationPromptOutcome.Cancelled;

    public static ElevationPromptOutcome ShowPrompt(
        string appName,
        string[] forwardArgs,
        string? alternateButtonText = null)
    {
        var win = new ElevationPromptWindow(appName, forwardArgs, alternateButtonText);
        win.ShowDialog();
        return win.Outcome;
    }

    private void RelaunchAdminButton_Click(object sender, RoutedEventArgs e)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            UacWarningText.Text = "Unable to resolve current executable path.";
            UacWarningBanner.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = BuildQuotedArgumentString(_forwardArgs)
            };

            Process.Start(psi);
            Outcome = ElevationPromptOutcome.RelaunchedElevated;
            DialogResult = true;
            Close();
        }
        catch
        {
            UacWarningBanner.Visibility = Visibility.Visible;
        }
    }

    private void FallbackButton_Click(object sender, RoutedEventArgs e)
    {
        Outcome = ElevationPromptOutcome.ContinueFallback;
        DialogResult = false;
        Close();
    }

    private static string BuildQuotedArgumentString(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            string arg = args[i];
            if (arg.Length == 0 || arg.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0)
            {
                sb.Append('"');
                sb.Append(arg.Replace("\"", "\\\""));
                // Escape trailing backslash inside quotes so Windows argv parser doesn't escape the closing quote
                if (arg.EndsWith('\\'))
                {
                    sb.Append('\\');
                }

                sb.Append('"');
            }
            else
            {
                sb.Append(arg);
            }
        }

        return sb.ToString();
    }
}
