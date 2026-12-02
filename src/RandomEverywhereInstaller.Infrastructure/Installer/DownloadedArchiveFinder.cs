using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>
/// Finds the folders a browser saves downloads to and, inside them, the archives of the packages that are still missing.
/// Only files whose name belongs to a catalog package are returned; nothing else in the folders is read or touched.
/// </summary>
public static class DownloadedArchiveFinder
{
    private static readonly string[] Extensions = [".zip", ".rar", ".7z"];

    /// <summary>The Windows Downloads folder plus the download folder set in Chrome, Edge, Brave and Firefox (only that one path is read).</summary>
    public static IReadOnlyList<string> DownloadFolders()
    {
        var folders = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (Directory.Exists(full) && !folders.Contains(full, StringComparer.OrdinalIgnoreCase)) folders.Add(full);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        Add(KnownDownloads());
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var relative in new[]
                 {
                     @"Google\Chrome\User Data", @"Microsoft\Edge\User Data", @"BraveSoftware\Brave-Browser\User Data"
                 })
            Add(ChromiumDownloadFolder(Path.Combine(local, relative)));
        Add(FirefoxDownloadFolder());
        return folders;
    }

    /// <summary>The newest archive of each wanted package found at the top level of the folders (a file still being written is skipped).</summary>
    public static IReadOnlyList<string> Find(IEnumerable<string> folders, SimulatorType simulator, IReadOnlySet<string> wantedPackageIds)
    {
        var files = new List<FileInfo>();
        foreach (var folder in folders)
        {
            try
            {
                files.AddRange(new DirectoryInfo(folder).EnumerateFiles()
                    .Where(file => Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        var found = new List<string>();
        foreach (var definition in PackageCatalog.All.Where(item => item.Simulators.Contains(simulator) && wantedPackageIds.Contains(item.Id)))
        {
            foreach (var file in files.Where(item => PackageNameMatcher.IsMatch(definition, item.FullName))
                         .OrderByDescending(item => item.LastWriteTimeUtc))
            {
                if (!IsComplete(file)) continue;
                found.Add(file.FullName);
                break;
            }
        }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsComplete(FileInfo file)
    {
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            return stream.Length > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ChromiumDownloadFolder(string userData)
    {
        try
        {
            var preferences = Path.Combine(userData, "Default", "Preferences");
            if (!File.Exists(preferences)) return null;
            using var stream = new FileStream(preferences, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.TryGetProperty("download", out var download) &&
                   download.TryGetProperty("default_directory", out var directory) &&
                   directory.ValueKind == JsonValueKind.String
                ? directory.GetString()
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string? FirefoxDownloadFolder()
    {
        try
        {
            var profiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mozilla", "Firefox", "Profiles");
            if (!Directory.Exists(profiles)) return null;
            foreach (var profile in Directory.EnumerateDirectories(profiles).OrderByDescending(Directory.GetLastWriteTimeUtc))
            {
                var prefs = Path.Combine(profile, "prefs.js");
                if (!File.Exists(prefs)) continue;
                var match = Regex.Match(File.ReadAllText(prefs), "user_pref\\(\"browser\\.download\\.dir\",\\s*\"(?<path>(?:[^\"\\\\]|\\\\.)*)\"\\)");
                if (match.Success) return Regex.Unescape(match.Groups["path"].Value);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    private static string? KnownDownloads()
    {
        try
        {
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            return SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var path) == 0 ? path : null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}
