using System.IO;
using System.Windows;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void PackageErrorAndSoundBurst()
    {
        using var f = new Fixture();
        const string path = @"D:\Community\68ponygt-actionpack-std-objects\nested";
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            var message = f.Vm.ErrorTitle(new PackagePathException(path, "Nested path follows a link."));
            Check(message.Contains(path, StringComparison.Ordinal) && message != f.Vm.L["C.Err.Link"] && !message.Contains("{0}", StringComparison.Ordinal), "Package error lost context or used storage guidance");
            var unknown = "Some package follows a link: " + path;
            Check(f.Vm.ErrorTitle(new IOException(unknown)) == unknown, "Generic package error mislabeled audio storage");
            Check(f.Vm.ErrorTitle(new IOException("Storage path follows a link/reparse point: D:\\audio")) == f.Vm.L["C.Err.Link"], "Real storage guidance removed");
            var retarget = new PackagePathException(path, "retarget", previous: @"D:\old", current: @"E:\new");
            var changed = f.Vm.ErrorTitle(retarget);
            Check(f.Vm.ErrorTitle(new AggregateException("Recovery pending", new IOException("Write failed"), retarget)) == changed,
                "Retarget during recovery did not reach the localized status line");
            Check(changed.Contains(path, StringComparison.Ordinal) && changed.Contains(@"D:\old", StringComparison.Ordinal) && changed.Contains(@"E:\new", StringComparison.Ordinal) && !changed.Contains("{1}", StringComparison.Ordinal), "Retarget explanation lost identities");
        }
        long now = 0;
        var gate = new ErrorNotificationSound(() => Interlocked.Read(ref now));
        var audible = 0;
        Parallel.For(0, 1000, _ => { if (gate.NextImage() == MessageBoxImage.Warning) Interlocked.Increment(ref audible); });
        Check(audible == 1, "Concurrent errors spammed sounds");
        now = 29_999; Check(gate.NextImage() == MessageBoxImage.None, "Cooldown ended early");
        now = 30_000; Check(gate.NextImage() == MessageBoxImage.Warning, "Next isolated error muted forever");
        Check(gate.NextImage() == MessageBoxImage.None, "Second burst was not suppressed");
    }
}
