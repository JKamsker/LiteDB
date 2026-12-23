using System.Diagnostics;
using System.Reflection;
using LiteDB;

namespace SpeedReport;

/// <summary>Reads the timers of the diagnosis build of the library, if this is one, and the sectors the machine wrote.</summary>
internal static class Diagnosis
{
    private static readonly Type? Timers = typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.Diag");

    public static void Reset() => Timers?.GetMethod("Reset", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

    /// <summary>{part: {us, count}} summed over all threads; empty without timers.</summary>
    public static Dictionary<string, long[]> Report()
    {
        var text = (string?)Timers?.GetMethod("Report", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null) ?? "";
        return text.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':'))
            .ToDictionary(x => x[0], x => new[] { long.Parse(x[1]), long.Parse(x[2]) });
    }

    /// <summary>Megabytes all whole disks of the machine have written so far, or -1.</summary>
    public static double DiskWrittenMegabytes()
    {
        if (!OperatingSystem.IsLinux()) return -1;
        double sectors = 0;
        foreach (var line in File.ReadLines("/proc/diskstats"))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (Directory.Exists("/sys/block/" + fields[2]) && !fields[2].StartsWith("loop", StringComparison.Ordinal)) sectors += double.Parse(fields[9]);
        }
        return sectors * 512 / 1_000_000;
    }

    public static double Milliseconds(Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        return watch.Elapsed.TotalMilliseconds;
    }
}
