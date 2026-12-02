using System.Text.Json;
using System.Text.Json.Nodes;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public enum GlobalFileState { Ok, Missing, Unreadable }

/// <summary>What the check of global.json found: its state, the values when it can be read, and why when it cannot.</summary>
public sealed record GlobalFileCheck(GlobalFileState State, string Path, string Detail, JsonObject? Values);

/// <summary>
/// global.json of the mission (offline mission settings): integrity check, a merge that writes only the options that were changed,
/// and the settings files kept by the app so a configuration survives the deletion of global.json.
/// </summary>
public static class MissionSettingsStore
{
    public const string FileName = "global.json";

    public static string GlobalPath(string workPath) => Path.Combine(workPath, FileName);

    /// <summary>Exists, is not empty, is one JSON object. Nothing is written.</summary>
    public static GlobalFileCheck Check(string workPath)
    {
        var path = GlobalPath(workPath);
        if (!File.Exists(path)) return new GlobalFileCheck(GlobalFileState.Missing, path, "The file does not exist.", null);
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new GlobalFileCheck(GlobalFileState.Unreadable, path, "The file is empty.", null);
            var node = JsonNode.Parse(text, null, new JsonDocumentOptions { AllowTrailingCommas = false });
            if (node is not JsonObject values) return new GlobalFileCheck(GlobalFileState.Unreadable, path, "The file is not a JSON object.", null);
            return new GlobalFileCheck(GlobalFileState.Ok, path, string.Empty, values);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new GlobalFileCheck(GlobalFileState.Unreadable, path, exception.Message, null);
        }
    }

    /// <summary>
    /// Writes the changed options into global.json, keeping every other key as it is. The previous file is copied into the backup folder first,
    /// the new one is written aside and moved over the old one, so a crash never leaves half a file.
    /// </summary>
    public static void Save(string workPath, IReadOnlyDictionary<string, JsonNode?> changes, string backupDirectory)
    {
        var path = GlobalPath(workPath);
        JsonObject root;
        if (File.Exists(path))
        {
            var check = Check(workPath);
            if (check.State != GlobalFileState.Ok) throw new InvalidDataException("global.json cannot be read, nothing was written: " + check.Detail);
            root = check.Values!;
            Directory.CreateDirectory(backupDirectory);
            // Content only, never File.Copy: File.Copy carries the NTFS encryption attribute of the source and fails with "Unable to encrypt the specified file"
            // when the backup folder cannot hold an encrypted file (issue 164). The backup is a plain new file.
            File.WriteAllBytes(Path.Combine(backupDirectory, "global-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + ".json"), File.ReadAllBytes(path));
        }
        else root = new JsonObject();
        foreach (var change in changes)
            root[change.Key] = change.Value?.DeepClone();
        var temp = path + ".tmp";
        ReplaceFile(temp, path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Moves the new content over the old file. File.Replace fails with "Parametro non corretto" (invalid parameter) on a file of an NTFS-encrypted
    /// folder such as the work folder of the mission (issue 164); then the content is written into the existing file (it keeps its attributes)
    /// and the temporary file is removed. The backup of the old file was already made by the caller.
    /// </summary>
    private static void ReplaceFile(string temp, string target, string content)
    {
        File.WriteAllText(temp, content);
        if (!File.Exists(target)) { File.Move(temp, target); return; }
        try { RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(temp, target, null); }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // File.Replace can fail half way (the temporary file may already be gone): the content is held in memory and written into the target.
            File.WriteAllText(target, content);
            try { File.Delete(temp); } catch (Exception) { }
        }
    }

    /// <summary>A configuration the app keeps: only the options of the settings page, as a plain JSON object.</summary>
    public static void WriteConfiguration(string file, IReadOnlyDictionary<string, JsonNode?> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var root = new JsonObject();
        foreach (var value in values) root[value.Key] = value.Value?.DeepClone();
        var temp = file + ".tmp";
        ReplaceFile(temp, file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static JsonObject ReadConfiguration(string file)
    {
        try { return JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidDataException("The file is not a JSON object."); }
        catch (JsonException exception) { throw new InvalidDataException(exception.Message, exception); }
    }

    /// <summary>The configuration of the last save, kept by the app next to its other data.</summary>
    public static string LastSavedFile(string folder) => Path.Combine(folder, "last-saved.json");
}
