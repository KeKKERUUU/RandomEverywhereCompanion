using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void LogPreparationFailureRecovers()
    {
        foreach (var denyAccess in new[] { false, true })
        {
            using var f = new Fixture();
            var export = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "chosen.log");
            Check(f.Vm.SaveDiagnosticsTo(export), "Could not create the explicit export");
            var original = File.ReadAllBytes(export);
            var logs = Path.GetDirectoryName(f.Vm.DefaultLogPath)!;
            var data = new DirectoryInfo(f.Vm.DataStoragePath);
            var previous = data.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var marker = "fixture original operation error " + Guid.NewGuid().ToString("N");
            if (denyAccess)
            {
                using var identity = WindowsIdentity.GetCurrent();
                var restricted = data.GetAccessControl();
                restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
                data.SetAccessControl(restricted);
            }
            else
            {
                Directory.Move(logs, logs + ".fixture");
                File.WriteAllText(logs, "fixture obstruction");
            }

            var errors = 0;
            void CountError() => errors++;
            SessionDiagnostics.ErrorRecorded += CountError;
            try
            {
                Exception? failure = null;
                try { _ = f.Vm.DefaultLogPath; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failure = error; }
                Check(denyAccess ? failure is UnauthorizedAccessException : failure is IOException, "Fixture must fail during directory preparation");
                Check(!f.Vm.AutoSaveDiagnostics(false), "Automatic save did not return failure");
                SessionDiagnostics.Write(marker, error: true);
                Pump();
                Check(errors == 1, "Automatic saving recursively reported the failure");
                f.Vm.SaveLogCommand.Execute(null);
                Check(f.Vm.Status == f.Vm.L["C.Diagnostics.SaveFailed"] && File.ReadAllBytes(export).SequenceEqual(original),
                    "Explicit save lost its localized failure or changed the earlier export");
            }
            finally
            {
                SessionDiagnostics.ErrorRecorded -= CountError;
                if (denyAccess)
                {
                    var restored = data.GetAccessControl();
                    restored.SetSecurityDescriptorSddlForm(previous, AccessControlSections.Access);
                    data.SetAccessControl(restored);
                }
                else { File.Delete(logs); Directory.Move(logs + ".fixture", logs); }
            }
            var path = f.Vm.DefaultLogPath; // Prove the real directory is usable again before exercising the retry.
            Check(f.Vm.AutoSaveDiagnostics(false), "Failed save throttled the next attempt (ACL fixture: " + denyAccess + ")");
            Check(File.ReadAllText(path).Contains(marker), "Recovered export lost the original error (ACL fixture: " + denyAccess + ")");
        }
    }
}
