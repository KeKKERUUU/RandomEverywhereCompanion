using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Storage;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

internal sealed record SoundXmlPatchFile(string Path, string ExpectedSha256, byte[] Content, DateTime? LastWriteTimeUtc = null, string? LogicalPath = null);

/// <summary>Durable all-or-restore writes; caller must supply freshly verified physical targets.</summary>
internal static class SoundXmlPatchTransaction
{
    internal sealed record Entry(string Target, string Backup, string Before, string After, DateTime? OriginalWriteTimeUtc = null);
    internal sealed record Receipt(string Community, int AddedEntries, List<ExpectedPackageFile> Files);
    internal sealed record Journal(string State, List<Entry> Files, Receipt? Receipt = null, bool ReceiptPending = false);
    internal static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    internal static IReadOnlyList<string> Pending(string dataRoot)
        => Operations(dataRoot).Where(operation => Read(operation).State is not ("Committed" or "Restored")).ToArray();

    internal static IReadOnlyList<string> PendingReceipts(string dataRoot)
        => Operations(dataRoot).Where(operation => Read(operation) is { State: "Committed", ReceiptPending: true }).ToArray();

    private static List<string> Operations(string dataRoot)
    {
        var root = CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(dataRoot), "SoundXmlRecovery");
        if (!Directory.Exists(root)) return [];
        var pending = new List<string>();
        foreach (var operation in Directory.EnumerateDirectories(root))
        {
            CompanionStoragePaths.RejectLinks(operation);
            _ = Read(operation);
            pending.Add(operation);
        }
        return pending;
    }

    internal static string Apply(string dataRoot, IReadOnlyList<SoundXmlPatchFile> files,
        Func<string, bool> allowedTarget, Func<bool> simulatorRunning, CancellationToken token,
        Action<int>? afterWrite = null, Receipt? receipt = null)
    {
        if (simulatorRunning()) throw new IOException("Sound integration is pending until MSFS closes.");
        var root = CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(dataRoot), "SoundXmlRecovery");
        Directory.CreateDirectory(root);
        foreach (var existing in Directory.EnumerateDirectories(root))
        {
            CompanionStoragePaths.RejectLinks(existing);
            var previous = Read(existing);
            if (previous.State != "Committed" && previous.State != "Restored" || previous.ReceiptPending)
                throw new IOException("Previous sound integration requires recovery: " + existing);
        }
        if (files.Select(f => Path.GetFullPath(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new IOException("Duplicate sound integration target.");
        // Preflight every target before creating an operation or changing anything.
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            Validate(file.Path, allowedTarget);
            if (Hash(File.ReadAllBytes(file.Path)) != file.ExpectedSha256)
                throw new IOException("Sound integration target changed: " + file.Path);
        }
        var operation = CompanionStoragePaths.ManagedPath(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(operation);
        var journal = new Journal("Preparing", [], receipt);
        Save(operation, journal);
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var file = files[i];
                Validate(file.Path, allowedTarget);
                var original = File.ReadAllBytes(file.Path);
                if (Hash(original) != file.ExpectedSha256) throw new IOException("Sound target changed during backup.");
                var backup = i + ".original";
                Write(Path.Combine(operation, backup), original, false);
                journal.Files.Add(new(Path.GetFullPath(file.Path), backup, Hash(original), Hash(file.Content), File.GetLastWriteTimeUtc(file.Path)));
                Save(operation, journal);
            }
            journal = journal with { State = "Applying" };
            Save(operation, journal);
            for (var i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (simulatorRunning()) throw new IOException("MSFS started during sound integration; restoring files.");
                Validate(files[i].Path, allowedTarget);
                if (Hash(File.ReadAllBytes(files[i].Path)) != journal.Files[i].Before)
                    throw new IOException("Sound target changed before writing.");
                Write(files[i].Path, files[i].Content, true, files[i].LastWriteTimeUtc);
                afterWrite?.Invoke(i);
            }
            token.ThrowIfCancellationRequested();
            if (simulatorRunning()) throw new IOException("MSFS started before sound integration finished.");
            VerifyReceiptTargets(journal);
            Save(operation, journal with { State = "Committed", ReceiptPending = receipt is not null });
            return operation;
        }
        catch
        {
            // Attempt restoration even if MSFS has just started. Locked files leave
            // the durable Applying/Preparing journal intact for subsequent recovery.
            Restore(operation, allowedTarget);
            throw;
        }
    }

    internal static void Recover(string operation, Func<string, bool> allowedTarget, Func<bool> simulatorRunning, string? community = null)
    {
        if (simulatorRunning()) throw new IOException("Recovery is waiting for MSFS to close.");
        Restore(operation, allowedTarget, community);
    }

    internal static Receipt CompleteReceipt(string operation, string dataRoot, string community)
    {
        var journal = Read(operation);
        var receipt = journal.Receipt ?? throw new IOException("Committed sound receipt is missing.");
        if (journal.State != "Committed" || !receipt.Community.Equals(Path.GetFullPath(community), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Sound receipt belongs to a different operation or Community folder.");
        if (journal.ReceiptPending)
        {
            VerifyReceiptTargets(journal);
            PackageIntegrityOverrides.RecordExpected(dataRoot, community, receipt.Files);
            Save(operation, journal with { ReceiptPending = false });
        }
        return receipt;
    }

    private static void Restore(string operation, Func<string, bool> allowedTarget, string? community = null)
    {
        var journal = Read(operation);
        if (journal.State == "Committed" || journal.State == "Restored") return;
        if (community is not null && journal.Receipt is { } receipt &&
            !string.Equals(receipt.Community, Path.GetFullPath(community), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Sound recovery belongs to another Community folder.");
        VerifyReceiptTargets(journal);
        var errors = new List<Exception>();
        for (var i = journal.Files.Count - 1; i >= 0; i--)
        {
            var entry = journal.Files[i];
            try
            {
                VerifyReceiptTarget(journal, i);
                Validate(entry.Target, allowedTarget);
                var backup = CompanionStoragePaths.ManagedPath(operation, entry.Backup);
                var bytes = File.ReadAllBytes(backup);
                if (Hash(bytes) != entry.Before) throw new IOException("Recovery backup hash mismatch: " + backup);
                var current = Hash(File.ReadAllBytes(entry.Target));
                if (current == entry.Before && (entry.OriginalWriteTimeUtc is null || File.GetLastWriteTimeUtc(entry.Target) == entry.OriginalWriteTimeUtc)) continue;
                if (current != entry.After && current != entry.Before) throw new IOException("Recovery target changed externally: " + entry.Target);
                VerifyReceiptTarget(journal, i);
                Write(entry.Target, bytes, true, entry.OriginalWriteTimeUtc);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { errors.Add(error); }
        }
        if (errors.Count > 0) throw new AggregateException("Sound recovery incomplete; backups retained. New patches and automatic exit must remain blocked.", errors);
        Save(operation, journal with { State = "Restored" });
    }

    // The receipt names logical files in preparation order. The journal stores the
    // physical files captured in that same order, including a partially prepared prefix.
    private static void VerifyReceiptTargets(Journal journal)
    {
        for (var i = 0; i < journal.Files.Count; i++) VerifyReceiptTarget(journal, i);
    }

    private static void VerifyReceiptTarget(Journal journal, int index)
    {
        if (journal.Receipt is not { } receipt) return;
        if (receipt.Files is null || receipt.Files.Count < journal.Files.Count || string.IsNullOrEmpty(receipt.Community) ||
            !Path.IsPathFullyQualified(receipt.Community) || receipt.Files[index]?.Path is not { Length: > 0 } logicalFile)
            throw new IOException("Incomplete sound package identity in recovery journal.");
        var parts = PackageFileInventory.Normalize(logicalFile).Split('/', 2);
        var physical = journal.Files[index].Target;
        if (parts.Length != 2 || string.IsNullOrEmpty(physical) || !Path.IsPathFullyQualified(physical))
            throw new IOException("Invalid sound package identity in recovery journal.");
        var suffix = Path.DirectorySeparatorChar + parts[1].Replace('/', Path.DirectorySeparatorChar);
        if (!physical.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Sound receipt and recovery target disagree.");
        var binding = Paths.CommunityPackagePaths.Package(receipt.Community, parts[0]);
        Core.Installer.PackagePathException.RequireSameTarget(binding.LogicalPath, physical[..^suffix.Length], binding.PhysicalPath);
    }

    private static Journal Read(string operation)
    {
        var file = CompanionStoragePaths.ManagedPath(operation, "journal.json");
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(file)) ?? throw new IOException("Invalid sound recovery journal.");
        if (journal.State is not ("Preparing" or "Applying" or "Committed" or "Restored") || journal.Files is null)
            throw new IOException("Invalid sound recovery state.");
        if (journal.ReceiptPending && (journal.State != "Committed" || journal.Receipt is null ||
            string.IsNullOrWhiteSpace(journal.Receipt.Community) || journal.Receipt.Files is null || journal.Receipt.Files.Count == 0))
            throw new IOException("Invalid pending sound receipt.");
        return journal;
    }

    private static void Save(string operation, Journal journal) =>
        Write(CompanionStoragePaths.ManagedPath(operation, "journal.json"), JsonSerializer.SerializeToUtf8Bytes(journal), true);

    private static void Validate(string target, Func<string, bool> allowed)
    {
        var name = Path.GetFileName(target);
        if (!Path.IsPathFullyQualified(target) ||
            (!name.Equals("sound.xml", StringComparison.OrdinalIgnoreCase) && !name.Equals("layout.json", StringComparison.OrdinalIgnoreCase)) || !allowed(target))
            throw new IOException("Unapproved sound integration target: " + target);
        CompanionStoragePaths.RejectLinks(target);
        if ((File.GetAttributes(target) & FileAttributes.ReadOnly) != 0)
            throw new IOException("Read-only sound integration target: " + target);
    }

    private static void Write(string destination, byte[] bytes, bool overwrite, DateTime? lastWriteTimeUtc = null)
    {
        CompanionStoragePaths.RejectLinks(destination);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            if (Hash(File.ReadAllBytes(temporary)) != Hash(bytes)) throw new IOException("Sound integration write verification failed.");
            if (lastWriteTimeUtc is { } modified) File.SetLastWriteTimeUtc(temporary, modified);
            CompanionStoragePaths.RejectLinks(destination);
            File.Move(temporary, destination, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
