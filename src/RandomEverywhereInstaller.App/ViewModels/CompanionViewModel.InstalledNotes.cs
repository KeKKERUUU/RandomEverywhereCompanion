using System.IO;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    private const int MaxInstalledNotesLength = 32 * 1024;
    public ICommand InstalledNotesCommand { get; private set; } = null!;
    internal static string RunningBuildKey => BuildKey(AppEdition.UpdateChannel, AppEdition.Version, AppEdition.BuildId);

    private static string BuildKey(string channel, string version, string? build)
    {
        if (!System.Version.TryParse(version, out var parsed)) return string.Empty;
        if (channel == "stable") return $"stable/{parsed}";
        return channel == "test" && build is { Length: 10 } && build.All(Uri.IsHexDigit)
            ? $"test/{parsed}/{build.ToLowerInvariant()}" : string.Empty;
    }

    private static bool ValidKey(string? key)
    {
        var parts = key?.Split('/');
        return parts is { Length: 2 or 3 } && !string.IsNullOrEmpty(key) &&
            BuildKey(parts[0], parts[1], parts.Length == 3 ? parts[2] : null) == key;
    }

    private static string BoundedNotes(string? notes) => notes is { Length: > 0 and <= MaxInstalledNotesLength } ? notes : string.Empty;

    internal void RememberUpdateNotes(ApplicationUpdateInfo update)
    {
        var next = BuildKey(update.Channel, update.Version.ToString(), update.BuildId);
        if (next.Length == 0) return;
        var receipt = _settings.Changelog ?? new AppChangelogReceipt(RunningBuildKey);
        SaveReceipt(receipt with { Pending = next, PendingNotes = BoundedNotes(update.Notes) });
    }

    private void RememberInstalledNotes(string key, string notes)
    {
        if (key.Length == 0 || key != RunningBuildKey || _settings.Changelog is not { } receipt || receipt.Installed != key) return;
        var bounded = BoundedNotes(notes);
        if (bounded.Length > 0 && bounded != receipt.Notes) SaveReceipt(receipt with { Notes = bounded });
    }

    internal void EstablishChangelogBaseline(string key)
    {
        if (ValidKey(key) && !ValidKey(_settings.Changelog?.Installed))
            SaveReceipt(new AppChangelogReceipt(key, CheckedNotes(key)));
    }

    internal void OfferInstalledChangelog(string key)
    {
        if (!ValidKey(key)) return;
        var receipt = _settings.Changelog;
        if (!ValidKey(receipt?.Installed))
        {
            EstablishChangelogBaseline(key);
            return;
        }
        if (receipt!.Installed == key) return;
        // A newly running identity is authoritative. A download or a failed setup is not an update.
        var current = new AppChangelogReceipt(key, receipt.Pending == key ? BoundedNotes(receipt.PendingNotes) : CheckedNotes(key));
        if (SaveReceipt(current) && _dialogs.Confirm(AppEdition.ProductName, T("C.Upd.AskNotes"), T("C.Upd.ReadNotes"), T("Action.Close")))
            ShowInstalledNotes(key);
    }

    private bool SaveReceipt(AppChangelogReceipt receipt)
    {
        var previous = _settings.Changelog;
        _settings.Changelog = receipt;
        try { _store.Save(_settings); return true; }
        catch (Exception error) when (CommandFailure.IsRecoverable(error))
        {
            _settings.Changelog = previous;
            System.Diagnostics.Trace.TraceWarning("Could not save installed-build notification: {0}", error.Message);
            return false;
        }
    }

    private string CheckedNotes(string key) =>
        _appReleaseNotes is { } notes && ValidKey(key) && key == BuildKey(notes.Channel, notes.Version.ToString(), notes.BuildId)
            ? BoundedNotes(notes.Notes) : string.Empty;

    internal void ShowInstalledNotes(string key)
    {
        var receipt = _settings.Changelog;
        var text = ValidKey(key) && receipt?.Installed == key ? BoundedNotes(receipt.Notes) : string.Empty;
        if (text.Length == 0) text = CheckedNotes(key);
        if (text.Length == 0)
        {
            // Optional release artifact compiled into this specific executable for manual/offline installs.
            using var stream = typeof(CompanionViewModel).Assembly.GetManifestResourceStream("InstalledReleaseNotes.json");
            text = ReadBundledNotes(stream, key);
        }
        _dialogs.ShowNotes(T("C.Upd.InstalledNotes"), DisplayReleaseNotes(text));
    }

    internal static string ReadBundledNotes(Stream? stream, string key)
    {
        if (stream is not { CanSeek: true, Length: > 0 and <= MaxInstalledNotesLength * 4 } || !ValidKey(key)) return string.Empty;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(stream);
            var root = json.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !root.TryGetProperty("identity", out var id) || id.ValueKind != System.Text.Json.JsonValueKind.String || id.GetString() != key ||
                !root.TryGetProperty("notes", out var notes) || notes.ValueKind != System.Text.Json.JsonValueKind.String) return string.Empty;
            return BoundedNotes(notes.GetString());
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or IOException) { return string.Empty; }
    }

}
