using System.Diagnostics;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public enum SoundXmlIntegrationState { Ready, Applied, Deferred, Pending, RecoveryRequired, Offered }

public sealed record SoundXmlIntegrationResult(SoundXmlIntegrationState State, int ChangedFiles,
    int AddedEntries, IReadOnlyList<string> Messages, string? BackupDirectory = null)
{
    public bool BlocksAutomaticExit => State is SoundXmlIntegrationState.Pending or SoundXmlIntegrationState.RecoveryRequired;
}

/// <summary>Serial maintenance entry point. Startup/close scheduling and presentation belong to the UI.</summary>
public sealed class SoundXmlIntegrationService(Func<bool>? simulatorRunning = null) : IDisposable
{
    public static bool HasPendingRecovery(string dataRoot) => SoundXmlPatchTransaction.Pending(dataRoot).Count > 0 || SoundXmlPatchTransaction.PendingReceipts(dataRoot).Count > 0;
    private readonly Func<bool> _simulatorRunning = simulatorRunning ?? IsSimulatorRunning;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // The host must await its maintenance task before disposing this service.
    public void Dispose() => _gate.Dispose();

    public Task<SoundXmlIntegrationResult> RunAsync(string community, string dataRoot, CancellationToken token) => RunAsync(community, dataRoot, true, token);

    /// <param name="apply">False only plans: when the XML would change the result is <see cref="SoundXmlIntegrationState.Offered"/> and nothing is written, so the user decides first.</param>
    public async Task<SoundXmlIntegrationResult> RunAsync(string community, string dataRoot, bool apply, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Run(community, dataRoot, apply, token), token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private SoundXmlIntegrationResult Run(string community, string dataRoot, bool apply, CancellationToken token)
    {
        var messages = new List<string>();
        var recoveryChecked = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var pending = SoundXmlPatchTransaction.Pending(dataRoot);
            var receipts = SoundXmlPatchTransaction.PendingReceipts(dataRoot);
            if (_simulatorRunning())
                return new(pending.Count + receipts.Count > 0 ? SoundXmlIntegrationState.RecoveryRequired : SoundXmlIntegrationState.Deferred,
                    0, 0, ["Sound integration is waiting for MSFS to close."]);
            var targets = SoundXmlTargetDiscovery.Discover(community, token);
            messages.AddRange(targets.Warnings);
            bool Allowed(string file) => targets.Files.Any(target => target.StillAuthorizes(file));
            foreach (var operation in pending)
            {
                token.ThrowIfCancellationRequested();
                SoundXmlPatchTransaction.Recover(operation, Allowed, _simulatorRunning, community);
                messages.Add("Recovered interrupted sound integration: " + operation);
            }
            recoveryChecked = true;
            var completedFiles = 0;
            var completedEntries = 0;
            foreach (var operation in receipts)
            {
                token.ThrowIfCancellationRequested();
                if (_simulatorRunning()) throw new IOException("Sound receipt completion is waiting for MSFS to close.");
                var receipt = SoundXmlPatchTransaction.CompleteReceipt(operation, dataRoot, community);
                completedFiles += receipt.Files.Count;
                completedEntries += receipt.AddedEntries;
                messages.Add("Completed integrity receipt for the already committed XML patch; no simulator files were rewritten: " + operation);
                messages.AddRange(receipt.Files.Select(file => "Previously committed: " + file.Path));
            }
            if (receipts.Count > 0)
                return new(SoundXmlIntegrationState.Applied, completedFiles, completedEntries, messages, receipts[^1]);
            var donor = SoundXmlDonorDiscovery.Inspect(community, token);
            messages.AddRange(donor.Problems);
            if (donor.Xml is null) return new(SoundXmlIntegrationState.Pending, 0, 0, messages);
            var plan = SoundXmlPatchPlanner.Build(targets.Files, donor.Xml, donor.InstalledCreators, DateTime.UtcNow, token);
            if (plan.MissingDonors.Count > 0)
            {
                messages.Add("Re-download the Andrew mission/Basepack ZIP; missing donor creators: " + string.Join(", ", plan.MissingDonors));
                return new(SoundXmlIntegrationState.Pending, 0, 0, messages);
            }
            if (plan.Files.Count == 0)
                return new(SoundXmlIntegrationState.Ready, 0, 0, messages);
            if (!apply)
            {
                messages.AddRange(plan.Files.Select(file => "To update: " + file.Path));
                return new(SoundXmlIntegrationState.Offered, plan.Files.Count, plan.AddedEntries, messages);
            }
            var plannedReceipt = new SoundXmlPatchTransaction.Receipt(Path.GetFullPath(community), plan.AddedEntries,
                plan.Files.Select(file => RandomEverywhereInstaller.Infrastructure.Installer.PackageIntegrityOverrides.Describe(community, file.LogicalPath!, file.Content)).ToList());
            var backup = SoundXmlPatchTransaction.Apply(dataRoot, plan.Files, Allowed, _simulatorRunning, token, receipt: plannedReceipt);
            try { SoundXmlPatchTransaction.CompleteReceipt(backup, dataRoot, community); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            {
                messages.Add("XML and layout changes were committed, but the integrity receipt is pending. Retry completes bookkeeping without applying the patch again. " + error.Message);
                return new(SoundXmlIntegrationState.Pending, plan.Files.Count, plan.AddedEntries, messages, backup);
            }
            messages.AddRange(plan.Files.Select(file => "Updated: " + file.Path));
            messages.Add("Existing entries and volumes were retained. Removing a voice pack does not remove XML entries.");
            return new(SoundXmlIntegrationState.Applied, plan.Files.Count, plan.AddedEntries, messages, backup);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Xml.XmlException or System.Text.Json.JsonException or AggregateException or InvalidOperationException)
        {
            messages.Add(error.ToString());
            try
            {
                if (!recoveryChecked || HasPendingRecovery(dataRoot))
                    return new(SoundXmlIntegrationState.RecoveryRequired, 0, 0, messages);
            }
            catch (Exception inspectionError) when (inspectionError is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                messages.Add(inspectionError.Message);
                return new(SoundXmlIntegrationState.RecoveryRequired, 0, 0, messages);
            }
            return new(SoundXmlIntegrationState.Pending, 0, 0, messages);
        }
    }

    public static bool IsSimulatorRunning() => SimulatorProcess.IsRunning();
}
