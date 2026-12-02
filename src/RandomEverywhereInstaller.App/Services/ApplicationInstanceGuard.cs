using System.IO;
using System.Security.Principal;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>Prevents simulator-triggered startup from creating a second audio session; a second launch by the user brings the running window forward.</summary>
internal sealed class ApplicationInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activation;
    private volatile bool _disposed;
    private ApplicationInstanceGuard(Mutex mutex, EventWaitHandle activation) { _mutex = mutex; _activation = activation; }

    private static string Name(string? testName) => testName ?? @"Local\RandomEverywhereCompanion-" + WindowsIdentity.GetCurrent().User!.Value;

    public static ApplicationInstanceGuard? TryAcquire(string? testName = null)
    {
        var name = Name(testName);
        var mutex = new Mutex(false, name, out var created);
        if (created) return new ApplicationInstanceGuard(mutex, new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show"));
        mutex.Dispose();
        return null;
    }

    /// <summary>Asks the running instance to show its window. False when it cannot be reached.</summary>
    public static bool SignalRunningInstance(string? testName = null)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(Name(testName) + "-show", out var handle)) return false;
            using (handle) return handle.Set();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { return false; }
    }

    public void ListenForActivation(Action onActivate)
    {
        new Thread(() =>
        {
            while (!_disposed)
            {
                try { _activation.WaitOne(); }
                catch (ObjectDisposedException) { return; }
                if (_disposed) return;
                onActivate();
            }
        }) { IsBackground = true, Name = "Companion activation" }.Start();
    }

    public void Dispose()
    {
        _disposed = true;
        try { _activation.Set(); } catch (ObjectDisposedException) { }
        _activation.Dispose();
        _mutex.Dispose();
    }
}
