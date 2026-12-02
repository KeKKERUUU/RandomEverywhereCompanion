using System.Reflection;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Issue 140: a receipt queued by a failed operation must not be verified by a later retry of the same package on the same engine.
    private static void FailedSessionReceiptsDoNotPoisonARetry()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-rcpt-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var installed = Directory.CreateDirectory(Path.Combine(community, "pkg")).FullName;
            File.WriteAllText(Path.Combine(installed, "a.txt"), "NEW-PAYLOAD");
            Directory.CreateDirectory(Path.Combine(root, "sessA", "staging", "pkg")); File.WriteAllText(Path.Combine(root, "sessA", "staging", "pkg", "a.txt"), "OLD-PAYLOAD");
            Directory.CreateDirectory(Path.Combine(root, "sessB", "staging", "pkg")); File.WriteAllText(Path.Combine(root, "sessB", "staging", "pkg", "a.txt"), "NEW-PAYLOAD");
            var engine = new InstallerEngine(new StubHttpMessageHandler(_ => throw new InvalidOperationException("no HTTP")));
            var type = typeof(InstallerEngine);
            var sessionType = type.GetNestedType("SessionPaths", BindingFlags.NonPublic)!;
            object Session(string name) => Activator.CreateInstance(sessionType, Path.Combine(root, name), Path.Combine(root, name, "dl"), Path.Combine(root, name, "staging"), Path.Combine(root, name, "backup"))!;
            void Queue(string name) => type.GetMethod("QueueReceipt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine,
                [community, "X", Path.Combine(root, name, "staging", "pkg"), PackageFileInventory.HashTree("pkg", Path.Combine(root, name, "staging", "pkg")), "", ""]);
            void Verify() { try { type.GetMethod("VerifyInstalledReceipts", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine, [community, "X"]); } catch (TargetInvocationException error) { throw error.InnerException!; } }

            Queue("sessA");
            type.GetMethod("DiscardReceipts", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine, [Session("sessA")]); // what the failure path does
            Queue("sessB");
            Verify(); // verified only against the new archive's own files
            True(((System.Collections.IList)type.GetField("_pendingReceipts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!).Count == 1, "140 C01: only the retry's receipt is queued");
            // Without the discard the stale list makes the verification fail (the defect).
            var engine2 = new InstallerEngine(new StubHttpMessageHandler(_ => throw new InvalidOperationException("no HTTP")));
            type.GetMethod("QueueReceipt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine2, [community, "X", Path.Combine(root, "sessA", "staging", "pkg"), PackageFileInventory.HashTree("pkg", Path.Combine(root, "sessA", "staging", "pkg")), "", ""]);
            type.GetMethod("QueueReceipt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine2, [community, "X", Path.Combine(root, "sessB", "staging", "pkg"), PackageFileInventory.HashTree("pkg", Path.Combine(root, "sessB", "staging", "pkg")), "", ""]);
            try { type.GetMethod("VerifyInstalledReceipts", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine2, [community, "X"]); throw new InvalidOperationException("The stale receipt did not fail: the control is not valid"); }
            catch (TargetInvocationException error) when (error.InnerException is RandomEverywhereInstaller.Core.Installer.InstallerException) { }
            // C03: another package's receipt and the same operation's other roots are untouched by a discard of a different session.
            Queue("sessB");
            type.GetMethod("DiscardReceipts", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine, [Session("sessA")]);
            True(((System.Collections.IList)type.GetField("_pendingReceipts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!).Count == 2, "140 C03: discarding one session keeps the receipts of another operation");
        }
        finally { Directory.Delete(root, true); }
    }
}
