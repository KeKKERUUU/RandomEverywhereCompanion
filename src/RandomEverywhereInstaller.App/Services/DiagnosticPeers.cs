using System.Collections.Concurrent;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Services;

internal static class DiagnosticPeers
{
    private static readonly ConcurrentDictionary<Guid, Func<Task>> Peers = new();
    private static string missingHistory = "";
    internal static Guid Add(Func<Task> capture)
    {
        var id = Guid.NewGuid(); Peers[id] = capture;
        SessionDiagnostics.Transcript.BeforeCaptureAsync = async () =>
        {
            await Task.WhenAll(Peers.Values.Select(peer => peer())).ConfigureAwait(false);
            if (Volatile.Read(ref missingHistory).Length > 0) throw new System.IO.IOException(missingHistory);
        };
        return id;
    }
    internal static void Remove(Guid id) => Peers.TryRemove(id, out _);
    internal static void Incomplete(Exception failure) => Volatile.Write(ref missingHistory, failure.Message);
}
