using System;

namespace kWiz.Core.Models;

public enum ScanThrottleMode
{
    Fast = 0,
    Balanced = 1,
    Low = 2
}

public static class ScanThrottleResolver
{
    public const string ThrottleEnvVar = "KWIZ_SCAN_THROTTLE";

    public static ScanThrottleMode ResolveDefault(ScanThrottleMode fallback = ScanThrottleMode.Fast)
    {
        string? raw = Environment.GetEnvironmentVariable(ThrottleEnvVar);
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse(raw.Trim(), ignoreCase: true, out ScanThrottleMode parsed))
        {
            return parsed;
        }

        return fallback;
    }

    public static int GetWorkerCount(ScanThrottleMode mode)
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        return mode switch
        {
            ScanThrottleMode.Fast => Math.Min(32, cores * 2),
            ScanThrottleMode.Balanced => Math.Max(2, cores / 2),
            ScanThrottleMode.Low => 1,
            _ => cores
        };
    }

    public static int GetMftReadBufferBytes(ScanThrottleMode mode, int bytesPerCluster)
    {
        int target = mode switch
        {
            ScanThrottleMode.Fast => 4 * 1024 * 1024,
            ScanThrottleMode.Balanced => 1 * 1024 * 1024,
            ScanThrottleMode.Low => 256 * 1024,
            _ => 1024 * 1024
        };

        int cluster = Math.Max(4096, bytesPerCluster);
        return Math.Max(cluster, (target / cluster) * cluster);
    }
}
