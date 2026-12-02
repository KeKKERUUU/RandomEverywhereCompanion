using System.Net;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void MissionDownloadWaits()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bytes = PublishedMission();
            foreach (var headers in new[] { true, false })
            foreach (var cancel in new[] { true, false })
            {
                var file = Path.Combine(root, Guid.NewGuid() + ".json");
                using var caller = new CancellationTokenSource();
                if (cancel) caller.CancelAfter(40);
                using var service = new MissionUpdateService(new WaitingMissionHandler(bytes, headers, true), TimeSpan.FromMilliseconds(150));
                try { service.DownloadAsync(MissionInfo(bytes), file, null, caller.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Wait unexpectedly completed"); }
                catch (OperationCanceledException) when (cancel) { }
                catch (ApplicationUpdateException error) when (!cancel) { Equal("MISSION-TIMEOUT", error.Code); }
                False(File.Exists(file), "Failed download left a partial file");
            }
            var phases = new List<DownloadPhase>();
            using (var service = new MissionUpdateService(new WaitingMissionHandler(bytes, false, false), TimeSpan.FromMilliseconds(150)))
            {
                var file = Path.Combine(root, "complete.json");
                var timer = System.Diagnostics.Stopwatch.StartNew();
                service.DownloadAsync(MissionInfo(bytes), file, new InlineMissionProgress(p => phases.Add(p.Phase)), CancellationToken.None).GetAwaiter().GetResult();
                True(timer.ElapsedMilliseconds > 150, "Fixture did not exceed one inactivity interval");
                True(File.ReadAllBytes(file).SequenceEqual(bytes), "Slow transfer changed bytes");
                Equal(DownloadPhase.Waiting, phases[0]);
                True(phases.Contains(DownloadPhase.Downloading), "Missing streaming phase");
                Equal(DownloadPhase.Verifying, phases[^1]);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class InlineMissionProgress(Action<ApplicationUpdateProgress> report) : IProgress<ApplicationUpdateProgress>
    { public void Report(ApplicationUpdateProgress value) => report(value); }

    private sealed class WaitingMissionHandler(byte[] bytes, bool headers, bool stall) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (headers) await Task.Delay(Timeout.Infinite, token);
            return new(HttpStatusCode.OK) { Content = new StreamContent(new WaitingMissionStream(bytes, stall)) };
        }
    }

    private sealed class WaitingMissionStream(byte[] bytes, bool stall) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stall && Position > 0) await Task.Delay(Timeout.Infinite, cancellationToken);
            await Task.Delay(25, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(Math.Max(8, (int)Length / 10), buffer.Length)], cancellationToken);
        }
    }
}
