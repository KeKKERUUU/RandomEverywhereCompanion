using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

// Test-only reporting and selection. Linked into the three executable harnesses;
// never referenced by an application project.
internal static class TestRun
{
    private static readonly List<KeyValuePair<string, double>> Timings = new List<KeyValuePair<string, double>>();
    private static readonly List<KeyValuePair<string, string>> Skipped = new List<KeyValuePair<string, string>>();
    private static string filter = "";
    internal static bool Verbose { get; private set; }
    internal static bool Stress { get; private set; }
    internal static int Count { get { return Timings.Count; } }
    internal static int SkippedCount { get { return Skipped.Count; } }

    internal static string[] Configure(string[] args)
    {
        // A test run never asks the real GitHub: the unauthenticated API limit is per IP and shared, and a run of dozens of window fixtures
        // each starting a full update check used up the limit of the person running the tests. Services built with a stub handler are unaffected.
        Environment.SetEnvironmentVariable("RE_NO_NETWORK", "1");
        var remaining = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--verbose": Verbose = true; break;
                case "--stress": Stress = true; break;
                case "--filter":
                    if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException("--filter requires a nonempty scenario-name fragment.");
                    if (filter.Length != 0) throw new ArgumentException("Specify --filter only once.");
                    filter = args[i]; break;
                default: remaining.Add(args[i]); break;
            }
        }
        return remaining.ToArray();
    }

    internal static bool Matches(string name)
    {
#if NETFRAMEWORK
        return filter.Length == 0 || name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
#else
        return filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase);
#endif
    }

    internal static void Record(string name, Stopwatch timer, bool passed)
    {
        timer.Stop();
        Timings.Add(new KeyValuePair<string, double>(name, timer.Elapsed.TotalSeconds));
        if (Verbose || !passed)
            Console.WriteLine((passed ? "PASS " : "FAIL ") + name + " (" + Seconds(timer.Elapsed.TotalSeconds) + "s)");
    }

    internal static void Skip(string name, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A skipped scenario needs a reason.");
        Skipped.Add(new KeyValuePair<string, string>(name, reason));
        if (Verbose) Console.WriteLine("SKIP " + name + ": " + reason);
    }

    internal sealed class UnavailableException : Exception
    {
        internal UnavailableException(string reason) : base(reason) { }
    }

    internal static bool HasSelection()
    {
        if (Count != 0) return true;
        if (!Verbose)
            foreach (var item in Skipped) Console.WriteLine("SKIP " + item.Key + ": " + item.Value);
        Console.Error.WriteLine("No runnable scenarios matched the selection; no successful test run is claimed.");
        return false;
    }

    internal static void ReportTimings()
    {
        Console.WriteLine("Executed " + Count + " scenarios in " + Seconds(Timings.Sum(item => item.Value)) + "s.");
        if (SkippedCount != 0) Console.WriteLine("Skipped " + SkippedCount + " unavailable scenarios; these are not counted as passed.");
        foreach (var group in Skipped.GroupBy(item => item.Value))
            Console.WriteLine("SKIP " + group.Count() + " scenarios: " + group.Key);
        foreach (var item in Timings.OrderByDescending(item => item.Value).Take(3))
            Console.WriteLine("SLOW " + Seconds(item.Value) + "s " + item.Key);
    }

    private static string Seconds(double value) { return value.ToString("0.000", CultureInfo.InvariantCulture); }
}
