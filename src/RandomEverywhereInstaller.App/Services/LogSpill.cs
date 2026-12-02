using System.IO;
using System.Text;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>The part of a log that did not fit in memory: appended to a file next to the session log (rule of Andrew, 2026-11-22), read back when the log is saved and removed once the final save succeeded.</summary>
internal sealed class LogSpill(string path)
{
    private readonly object _gate = new();
    internal string Path { get; } = path;

    internal void Append(string[] lines)
    {
        if (lines.Length == 0) return;
        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* memory keeps running; the part is lost only if the disk is not writable */ }
        }
    }

    internal string ReadAll()
    {
        lock (_gate)
        {
            try { return File.Exists(Path) ? File.ReadAllText(Path, Encoding.UTF8).TrimEnd() : ""; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
        }
    }

    internal void Delete()
    {
        lock (_gate) { try { File.Delete(Path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
    }
}
