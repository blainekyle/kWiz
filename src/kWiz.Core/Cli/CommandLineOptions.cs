using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using kWiz.Core.Models;

namespace kWiz.Core.Cli;

public static class ExitCodes
{
    public const int Success = 0;
    public const int Error = 1;
    public const int AuthOrPermissionFailure = 2;
}

public sealed class CommandLineOptions
{
    public string? ScanTarget { get; set; }
    public string? ExportSnapshotPath { get; set; }
    public string? ExportCsvPath { get; set; }
    public bool Headless { get; set; }
    public bool ShowHelp { get; set; }
    public ScanThrottleMode? ThrottleOverride { get; set; }

    /// <summary>
    /// Holds values for host-registered extension flags (keyed by normalized flag name, e.g. "--profile").
    /// </summary>
    public Dictionary<string, string> ExtensionValues { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> ParseErrors { get; } = new();

    public bool HasAnyCliAction =>
        Headless ||
        ShowHelp ||
        !string.IsNullOrWhiteSpace(ScanTarget) ||
        !string.IsNullOrWhiteSpace(ExportSnapshotPath) ||
        !string.IsNullOrWhiteSpace(ExportCsvPath) ||
        ExtensionValues.Count > 0;

    public static CommandLineOptions Parse(
        string[] args,
        IReadOnlySet<string>? registeredValuedExtensions = null)
    {
        var opts = new CommandLineOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string lower = arg.ToLowerInvariant();
            switch (lower)
            {
                case "-h":
                case "--help":
                case "/?":
                    opts.ShowHelp = true;
                    break;

                case "--headless":
                    opts.Headless = true;
                    break;

                case "--scan":
                    if (TryReadValue(args, ref i, out string? scanPath))
                    {
                        opts.ScanTarget = NormalizeCliPath(scanPath!);
                    }
                    else
                    {
                        opts.ParseErrors.Add("--scan requires a <DriveOrPath> value.");
                    }
                    break;

                case "--export-snapshot":
                    if (TryReadValue(args, ref i, out string? snapPath))
                    {
                        opts.ExportSnapshotPath = NormalizeCliPath(snapPath!);
                    }
                    else
                    {
                        opts.ParseErrors.Add("--export-snapshot requires an <OutputPath.json.gz> value.");
                    }
                    break;

                case "--export-csv":
                    if (TryReadValue(args, ref i, out string? csvPath))
                    {
                        opts.ExportCsvPath = NormalizeCliPath(csvPath!);
                    }
                    else
                    {
                        opts.ParseErrors.Add("--export-csv requires an <OutputPath.csv> value.");
                    }
                    break;

                case "--throttle":
                    if (TryReadValue(args, ref i, out string? throttleRaw) &&
                        Enum.TryParse(throttleRaw, ignoreCase: true, out ScanThrottleMode mode))
                    {
                        opts.ThrottleOverride = mode;
                    }
                    else
                    {
                        opts.ParseErrors.Add("--throttle requires Fast, Balanced, or Low.");
                    }
                    break;

                default:
                    if (registeredValuedExtensions is not null && registeredValuedExtensions.Contains(lower))
                    {
                        if (TryReadValue(args, ref i, out string? extVal))
                        {
                            opts.ExtensionValues[lower] = NormalizeCliPath(extVal!);
                        }
                        else
                        {
                            opts.ParseErrors.Add($"{lower} requires a value.");
                        }
                    }
                    else
                    {
                        opts.ParseErrors.Add($"Unrecognized argument: '{arg}'.");
                    }
                    break;
            }
        }

        return opts;
    }

    private static bool TryReadValue(string[] args, ref int index, out string? value)
    {
        if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            index++;
            value = args[index];
            return true;
        }

        value = null;
        return false;
    }

    public static string NormalizeCliPath(string raw)
    {
        string trimmed = raw.Trim().Trim('"');
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed + "\\";
        }

        return trimmed;
    }
}

public static class ConsoleAttachmentHelper
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    public static bool TryAttachParentConsole()
    {
        try
        {
            return AttachConsole(AttachParentProcess);
        }
        catch
        {
            return false;
        }
    }

    public static void DetachConsole()
    {
        try
        {
            FreeConsole();
        }
        catch
        {
            // Ignore detach errors.
        }
    }
}
