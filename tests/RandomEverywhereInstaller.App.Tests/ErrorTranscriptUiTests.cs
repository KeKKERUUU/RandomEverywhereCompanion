using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Controls;
using System.Windows.Data;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void ErrorTranscriptStatusIsReadOnlyAndLocalized()
    {
        using var f = new Fixture(); var view = f.Options(); view.SelectPage("Diagnostics");
        var status = (TextBlock)view.FindName("AutomaticErrorReportStatus");
        Check(BindingOperations.GetBinding(status, TextBlock.TextProperty)?.Mode == BindingMode.OneWay && status.TextWrapping == System.Windows.TextWrapping.Wrap,
            "Automatic report status is editable, TwoWay or unwrapped.");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture); view.UpdateLayout(); Pump();
            Check(status.Text.Contains("ErrorReports", StringComparison.Ordinal) && !status.Text.Contains("C.ErrorReports", StringComparison.Ordinal), "Saved/failure location unavailable in " + culture);
            Check(f.Vm.L["C.Diagnostics.MemoryHint"].Length > 100, "Full history/privacy explanation missing in " + culture);
        }
        Check(!f.Vm.SaveDiagnosticsTo(null), "Cancelled manual export produced output.");
    }

    private static void WorkerTranscriptFramesRetainWholeEntries()
    {
        var large = "worker-first-" + new string('q', 2_000_000) + "-worker-last";
        var timestamp = new DateTime(2026, 10, 30, 11, 0, 0, DateTimeKind.Utc);
        var bytes = Encoding.UTF8.GetBytes(large);
        var line = "L|" + timestamp.Ticks.ToString(CultureInfo.InvariantCulture) + "|0|" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "|" + Convert.ToBase64String(bytes) + "\n";
        using var output = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(line)));
        using var input = new StreamWriter(new MemoryStream());
        TranscriptEntry? received = null;
        var previous = SessionDiagnostics.Transcript.Observer;
        try
        {
            SessionDiagnostics.Transcript.Observer = record => { if (record.Source == "Worker/frame-fixture") received = record; };
            var receiver = new WorkerTranscriptReceiver(output, input, "Worker/frame-fixture");
            receiver.Completion.GetAwaiter().GetResult(); receiver.CaptureBoundaryAsync().GetAwaiter().GetResult();
            Check(received is not null && received.Text == large && received.Utc == timestamp, "Worker transport truncated text, timestamps or source.");
            using var empty = new StreamReader(new MemoryStream());
            var missing = new WorkerTranscriptReceiver(empty, input, "Worker/missing-fixture");
            var rejected = false;
            try { missing.Completion.GetAwaiter().GetResult(); }
            catch (IOException) { rejected = true; }
            Check(rejected, "A worker stream ending before its first history entry was falsely accepted as complete.");
        }
        finally { SessionDiagnostics.Transcript.Observer = previous; }
    }

    private static async Task<int> ErrorTranscriptWorkerSmoke()
    {
        var root = Path.Combine(Path.GetTempPath(), "RE-ErrorIPC-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var reports = Path.Combine(root, "HostReports"); SessionDiagnostics.EnableAutomaticErrors(reports);
        SessionDiagnostics.Write("HOST-EARLIEST");
        var client = new CompanionRuntimeClient(Path.Combine(root, "audio"), null, Path.Combine(root, "recovery"));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            _ = await client.RequestAsync("state", cancellationToken: timeout.Token);
            try { _ = await client.RequestAsync("deliberately-invalid-fixture-command", cancellationToken: timeout.Token); throw new IOException("Worker accepted an unknown command."); }
            catch (InvalidOperationException) { }
            await SessionDiagnostics.Transcript.FlushAsync();
            Check(SessionDiagnostics.Transcript.LastError.Length == 0, SessionDiagnostics.Transcript.LastError);
            var first = File.ReadAllText(SessionDiagnostics.Transcript.LastPath);
            Check(first.Contains("HOST-EARLIEST", StringComparison.Ordinal) && first.Contains("Worker diagnostic session started", StringComparison.Ordinal) &&
                first.Contains("Worker.Dispatch", StringComparison.Ordinal) && first.Contains("[Worker/", StringComparison.Ordinal), "Actual worker error lost host/worker history, source or stack.");
            await client.DisposeAsync();
            client = new CompanionRuntimeClient(Path.Combine(root, "audio"), null, Path.Combine(root, "recovery"));
            _ = await client.RequestAsync("state", cancellationToken: timeout.Token);
            SessionDiagnostics.ReportError(new IOException("HOST-LATER", new InvalidDataException("INNER-SENTINEL")));
            await SessionDiagnostics.Transcript.FlushAsync();
            var later = File.ReadAllText(SessionDiagnostics.Transcript.LastPath);
            Check(later.Contains("HOST-EARLIEST", StringComparison.Ordinal) && later.Contains("INNER-SENTINEL", StringComparison.Ordinal) &&
                later.Split("Worker diagnostic session started", StringSplitOptions.None).Length >= 3, "Host error lost a previous/restarted worker session.");
            Console.WriteLine("PASS Actual net48 worker error + full host aggregation, asynchronous barriers, restart and shutdown; no audio or simulator.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { await client.DisposeAsync(); Directory.Delete(root, true); }
    }
}
