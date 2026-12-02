using System.Runtime.InteropServices;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

internal sealed class InstallerLog
{
    private readonly BoundedLogBuffer _buffer = new();

    public InstallerLog(string runtimeDirectoryName)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8];
        // Planned export destination only. Reading/logging never creates it.
        DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            runtimeDirectoryName, "Logs", stamp);
        Info("APP-ENVIRONMENT", "In-memory diagnostic session initialized.", new
        {
            applicationVersion = typeof(InstallerLog).Assembly.GetName().Version?.ToString(),
            framework = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            culture = System.Globalization.CultureInfo.CurrentCulture.Name,
            uiCulture = System.Globalization.CultureInfo.CurrentUICulture.Name,
            timeZone = TimeZoneInfo.Local.Id,
            processId = Environment.ProcessId
        });
    }

    public string DirectoryPath { get; }
    public string Text => _buffer.ToString();
    public void Info(string code, string message, object? data = null) => Write("INFO", code, message, data);
    public void Warning(string code, string message, object? data = null) => Write("WARNING", code, message, data);
    public void Error(string code, string message, object? data = null) => Write("ERROR", code, message, data);
    public void Success(string code, string message, object? data = null) => Write("SUCCESS", code, message, data);

    private void Write(string level, string code, string message, object? data)
    {
        // Diagnostic serialization must never interrupt installation or rollback.
        var details = InstallerDiagnosticDetails.Format(data);
        // Exceptions arrive as complete text from the engine. Retain it BEFORE
        // optional JSON formatting and presentation limits; never inspect arbitrary getters here.
        if (data is string raw) SessionDiagnostics.Record("Installer/details", raw);
        var text = $"{DateTimeOffset.Now:O} [{level}] [{code}] {message}{details}";
        _buffer.Append(text);
        SessionDiagnostics.Write(text, "Installer", level == "ERROR");
    }
}
