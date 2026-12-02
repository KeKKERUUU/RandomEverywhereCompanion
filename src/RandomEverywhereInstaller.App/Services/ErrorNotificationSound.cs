using System.Windows;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>Rate-limits only host notification sounds, never mission audio or diagnostic capture.</summary>
internal sealed class ErrorNotificationSound(Func<long>? milliseconds = null)
{
    internal static ErrorNotificationSound Shared { get; } = new();
    private readonly Func<long> _milliseconds = milliseconds ?? (() => Environment.TickCount64);
    private readonly object _sync = new();
    private long? _lastSound;

    internal MessageBoxImage NextImage()
    {
        lock (_sync)
        {
            var now = _milliseconds();
            if (_lastSound is { } last && now - last < 30_000) return MessageBoxImage.None;
            _lastSound = now;
            return MessageBoxImage.Warning;
        }
    }
}
