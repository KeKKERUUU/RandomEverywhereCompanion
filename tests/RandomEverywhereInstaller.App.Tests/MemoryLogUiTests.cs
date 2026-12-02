using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void RuntimeLogArchiveCoversTheSession()
    {
        using var f = new Fixture();
        var pad = new string('x', 100);
        // 100 snapshots of 150 messages, each snapshot repeating the last 50 of the one before (the worker always sends its tail).
        long last = -1;
        for (var i = 0; i < 100; i++)
        {
            var from = Math.Max(0, i * 100 - 50);
            var to = i * 100 + 99;
            f.Vm.ArchiveRuntimeLog(Enumerable.Range(from, to - from + 1).Select(n => "m" + n + " " + pad).ToArray(), to);
            last = to;
        }
        var text = f.Vm.RuntimeArchiveText;
        Check(text.Contains("m0 ", StringComparison.Ordinal) && text.Contains("m" + last + " ", StringComparison.Ordinal), "The archive lost the start or the end of the session.");
        Check(text.Split("m5000 ", StringSplitOptions.None).Length == 2, "Overlapping snapshots duplicated messages.");
        Check(text.Length < RandomEverywhereInstaller.App.ViewModels.CompanionViewModel.RuntimeArchiveCharacters, "The archive exceeded its 2 MB budget.");
        f.Vm.ArchiveRuntimeLog(["gap " + pad], last + 500);
        Check(f.Vm.RuntimeArchiveText.Contains("449 messages", StringComparison.Ordinal) || f.Vm.RuntimeArchiveText.Contains("499 messages", StringComparison.Ordinal), "A gap between snapshots is not marked in the log.");
        f.Vm.ArchiveRuntimeLog(["restarted " + pad], 3);
        Check(f.Vm.RuntimeArchiveText.Contains("restarted", StringComparison.Ordinal), "A restarted runtime was not archived.");
        var root = Path.GetDirectoryName(f.WorkFolder)!;
        var path = Path.Combine(root, "whole-session.log");
        Check(f.Vm.SaveDiagnosticsTo(path), "Explicit save failed.");
        var saved = File.ReadAllText(path);
        Check(saved.Contains("m0 ", StringComparison.Ordinal) && saved.Contains("m" + last + " ", StringComparison.Ordinal), "The saved log does not cover the whole session.");
    }

    private static void MemoryLogDisplayAndExplicitSave()
    {
        using var f = new Fixture();
        var root = Path.GetDirectoryName(f.WorkFolder)!;
        var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToArray();
        var view = f.Options(); view.SelectPage("Diagnostics");
        var box = (TextBox)view.FindName("DiagnosticLogText");
        Check(box.IsReadOnly && !box.IsUndoEnabled && BindingOperations.GetBinding(box, TextBox.TextProperty)?.Mode == BindingMode.OneWay,
            "Diagnostic control can accumulate undo history or edit a readonly source.");
        var notifications = 0;
        f.Vm.PropertyChanged += (_, e) => { if (e.PropertyName == "DiagnosticText") notifications++; };
        // Twenty batches already wrap the bounded display repeatedly. Keep the
        // original long-flight volume available explicitly via --stress.
        for (var i = 0; i < (TestRun.Stress ? 1000 : 20); i++)
            f.Vm.ApplyRuntimeLog(Enumerable.Range(i * 150, 150).Select(n => n + " \a" + new string('x', 500)));
        var oversized = new string('z', TestRun.Stress ? 2_000_000 : 131_072);
        f.Vm.ApplyRuntimeLog([oversized, "last-line"]);
        var notified = notifications;
        f.Vm.ApplyRuntimeLog([oversized, "last-line"]);
        Check(notifications == notified, "Unchanged snapshots repeatedly rebuild the readonly control.");
        view.Measure(new Size(1000, 520)); view.Arrange(new Rect(0, 0, 1000, 520)); view.UpdateLayout(); Pump();
        Check(box.Text == f.Vm.DiagnosticText && box.Text.Contains("last-line", StringComparison.Ordinal) && box.Text.Length < 100000 && !box.Text.Contains('\a'),
            "Large logs corrupt the readonly display, exceed its budget or retain bell controls.");
        var fatal = App.CaptureFatalDiagnostics(new InvalidOperationException("fixture fatal diagnostic"));
        Check(fatal.Contains("fixture fatal diagnostic", StringComparison.Ordinal), "Fatal details were lost.");
        Check(fatal.Contains("OS:", StringComparison.Ordinal) && fatal.Contains("Framework:", StringComparison.Ordinal) &&
            fatal.Contains("ProcessArchitecture:", StringComparison.Ordinal), "Memory-only fatal reporting lost diagnostic environment context.");
        Check(!f.Vm.SaveDiagnosticsTo(null), "Cancelling export wrote a log.");
        Check(before.SequenceEqual(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order()), "Logging or cancelled export wrote files.");
        var path = Path.Combine(root, "chosen.log");
        Check(f.Vm.SaveDiagnosticsTo(path), "Explicit save failed.");
        Check(File.ReadAllText(path).Contains("last-line", StringComparison.Ordinal), "Export omitted runtime tail.");
        f.Vm.ApplyRuntimeLog(["after export"]);
        Check(!File.ReadAllText(path).Contains("after export", StringComparison.Ordinal), "Export became an automatic streaming file.");
        Check(f.Vm.LogFiles.Single(row => row.Path == path).Exists, "Saved log is unavailable for explicit sharing.");
        var original = File.ReadAllBytes(path);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = false;
            try { DiagnosticLogExport.SaveSnapshot(path, "replacement"); }
            catch (IOException) { failed = true; }
            catch (UnauthorizedAccessException) { failed = true; }
            Check(failed, "Locked export was unexpectedly replaced.");
        }
        Check(original.SequenceEqual(File.ReadAllBytes(path)) && Directory.GetFiles(root, ".diagnostic-*.tmp").Length == 0, "Failed export damaged original or left staging behind.");
    }

    // Closing the application saves its automatic log (user request 2026-11-08); only explicit exports must stay untouched.
    private static bool IsAutomaticLog(string file) => Path.GetFileName(file).StartsWith("RandomEverywhereCompanion-", StringComparison.Ordinal) && file.EndsWith(".log", StringComparison.Ordinal);

    private static void SavedLogSurvivesRestart()
    {
        using var f = new Fixture();
        var root = Path.GetDirectoryName(f.WorkFolder)!;
        var path = Path.Combine(root, "saved-session.log");
        f.Vm.ApplyRuntimeLog(["persisted diagnostic snapshot"]);
        Check(f.Vm.SaveDiagnosticsTo(path), "Initial export failed.");

        void VerifyFreshSession(string expected, bool exists = true)
        {
            foreach (var preload in new[] { false, true })
            {
                var files = Directory.GetFiles(root, "*.log", SearchOption.AllDirectories).Where(file => !IsAutomaticLog(file)).Order().ToDictionary(file => file, File.ReadAllBytes);
                var next = new CompanionViewModel(f.Localization, f.Engine, f.Installer, f.Store, () => [], initialSettings: preload ? f.Store.Load() : null);
                try
                {
                    next.RefreshWorkFileViews();
                    Check(next.LogFiles.Last().Exists == exists && (!exists || next.LogFiles.Last().Path == expected),
                        "Fresh session lost the saved log reference or recreated a missing export; preload=" + preload);
                    next.ApplyRuntimeLog(["new session, memory only"]);
                    _ = next.DiagnosticText;
                    Check(files.Keys.SequenceEqual(Directory.GetFiles(root, "*.log", SearchOption.AllDirectories).Where(file => !IsAutomaticLog(file)).Order()),
                        "A fresh session created a diagnostic file without an export click.");
                    foreach (var (file, bytes) in files)
                        Check(bytes.SequenceEqual(File.ReadAllBytes(file)), "Restart or logging changed an exported snapshot: " + file);
                }
                finally { next.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
        }

        VerifyFreshSession(path);
        var preferences = File.ReadAllBytes(f.SettingsPath);
        Check(!f.Vm.SaveDiagnosticsTo(null), "Cancelled export succeeded.");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = false;
            try { f.Vm.SaveDiagnosticsTo(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
            Check(failed, "Locked export unexpectedly succeeded.");
        }
        Check(preferences.SequenceEqual(File.ReadAllBytes(f.SettingsPath)), "Cancelled/failed export changed the saved reference.");
        VerifyFreshSession(path);

        var second = Path.Combine(root, "second-session.log");
        using (var locked = new FileStream(f.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            IOException? failure = null;
            try { f.Vm.SaveDiagnosticsTo(second); }
            catch (IOException error) { failure = error; }
            Check(failure is not null && failure.Message.Contains(second, StringComparison.Ordinal) && failure.InnerException is not null,
                "A reference-persistence failure did not report the successful export and original cause.");
            Check(File.Exists(second) && f.Vm.LogFiles.Last().Path == second,
                "Failed reference persistence lost the exported file or its current-session link.");
        }
        Check(preferences.SequenceEqual(File.ReadAllBytes(f.SettingsPath)), "Failed settings save damaged prior preferences.");
        VerifyFreshSession(path);
        Check(f.Vm.SaveDiagnosticsTo(second), "Retry did not save the exported-log reference.");
        VerifyFreshSession(second);
        File.Delete(second);
        VerifyFreshSession(second, exists: false);
        Check(!File.Exists(second), "Missing log was recreated automatically.");
        foreach (var unavailable in new[] { Path.Combine(root, "missing-parent", "old.log"), root, "invalid\0reference" })
        {
            var settings = f.Store.Load(); settings.SavedDiagnosticLogPath = unavailable; f.Store.Save(settings);
            VerifyFreshSession(unavailable, exists: false);
        }
    }
}
