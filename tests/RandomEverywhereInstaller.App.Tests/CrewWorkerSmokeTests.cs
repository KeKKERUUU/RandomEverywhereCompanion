using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static async Task<int> CrewWorkerSmoke()
    {
        var root = Path.Combine(Path.GetTempPath(), "RE-CrewWorker-" + Guid.NewGuid().ToString("N"));
        var expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        Check(Path.GetDirectoryName(Path.GetFullPath(root)) == expectedParent && Path.GetFileName(root).StartsWith("RE-CrewWorker-", StringComparison.Ordinal),
            "Unexpected worker fixture cleanup path");
        Directory.CreateDirectory(root);
        var client = new CompanionRuntimeClient(root);
        int? processId = null;
        var disposed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Task<JsonElement> Request(string operation, string name = "", string next = "", bool confirmed = false) =>
                client.RequestAsync("crew-presets", new { Operation = operation, Name = name, NewName = next, Confirmed = confirmed }, cancellationToken: timeout.Token);
            var initial = await Request("list");
            processId = ((Process?)typeof(CompanionRuntimeClient).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client))?.Id;
            Check(processId.HasValue && client.IsStarted, "Real worker did not start");
            Check(!initial.GetProperty("State").GetProperty("Running").GetBoolean(), "Worker unexpectedly started audio");
            var preferences = initial.GetProperty("State").GetProperty("Preferences").GetRawText();
            var saved = await Request("save", "First crew");
            Check(saved.GetProperty("Presets").GetArrayLength() == 1, "IPC save did not persist a crew");
            await Request("duplicate", "First crew", "Second crew");
            await Request("rename", "Second crew", "Renamed crew");
            var loaded = await Request("load", "First crew");
            Check(loaded.GetProperty("State").GetProperty("Preferences").GetRawText() == preferences,
                "IPC crew load changed unrelated runtime preferences");
            Check(!loaded.GetProperty("State").GetProperty("Running").GetBoolean(), "Crew load started playback");
            var deleted = await Request("delete", "Renamed crew", confirmed: true);
            Check(deleted.GetProperty("Presets").GetArrayLength() == 1, "IPC deletion did not retain exactly the first crew");
            // Issue 149 C03: a speech-lane request is answered by the real worker at once (a synchronous pipe made it wait for the next request) and together with a main-lane one.
            using var laneTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var speechStop = client.RequestAsync("speech-stop", cancellationToken: laneTimeout.Token);
            var mainState = client.RequestAsync("state", cancellationToken: laneTimeout.Token);
            await Task.WhenAll(speechStop, mainState);
            Check(!speechStop.Result.GetProperty("Active").GetBoolean(), "The speech lane of the real worker answered");
            var pruneResult = await client.RequestAsync("cache-prune", cancellationToken: timeout.Token);
            Check(pruneResult.TryGetProperty("Pruned", out var prunedElem) && prunedElem.GetInt32() >= 0, "IPC cache-prune returned pruned count");
            var purgeResult = await client.RequestAsync("cache-purge", cancellationToken: timeout.Token);
            Check(purgeResult.TryGetProperty("Files", out var filesElem) && purgeResult.TryGetProperty("BytesFreed", out var bytesElem), "IPC cache-purge returned files and bytes");
            await client.DisposeAsync();
            disposed = true;
            Check(!client.IsStarted, "Worker still reported started after disposal");
            try
            {
                using var process = Process.GetProcessById(processId!.Value);
                Check(process.HasExited, "Owned worker remained running after disposal");
            }
            catch (ArgumentException) { }
            client = new CompanionRuntimeClient(root);
            disposed = false;
            var restarted = await Request("list");
            Check(restarted.GetProperty("Presets").GetArrayLength() == 1 &&
                restarted.GetProperty("Presets")[0].GetProperty("Name").GetString() == "First crew",
                "New worker process did not reload the retained preset from disk");
            var reloaded = await Request("load", "First crew");
            Check(!reloaded.GetProperty("State").GetProperty("Running").GetBoolean() &&
                reloaded.GetProperty("State").GetProperty("Preferences").GetRawText() == preferences,
                "Preset reload after restart changed preferences or started playback");
            await client.RequestAsync("configure", new { Mode = "synthetic" }, cancellationToken: timeout.Token);
            var testResult = await client.RequestAsync("test", new { Text = "<actor1><speed:1.1><vol:70>Test text." }, cancellationToken: timeout.Token);
            Check(testResult.TryGetProperty("Running", out _), "Worker test action did not return snapshot");
            processId = ((Process?)typeof(CompanionRuntimeClient).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client))?.Id;
            await client.DisposeAsync(); disposed = true;
            Check(!client.IsStarted, "Restarted worker remained connected after disposal");
            try
            {
                using var process = Process.GetProcessById(processId!.Value);
                Check(process.HasExited, "Restarted owned worker remained running");
            }
            catch (ArgumentException) { }
            Console.WriteLine("PASS Real worker IPC crew save/duplicate/rename/load/delete, process restart, persisted reload and shutdown; no start command, playback or simulator connection.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            if (!disposed) await client.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
