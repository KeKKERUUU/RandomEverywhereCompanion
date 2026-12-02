using System.IO;
using System.Security.Cryptography;
using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void InstalledPayloadIntegrity()
    {
        var root = Path.Combine(Path.GetTempPath(), "RE-PayloadTests-" + Guid.NewGuid().ToString("N"));
        var directory = Directory.CreateDirectory(Path.Combine(root, "Runtime")).FullName;
        try
        {
            var names = new[] { "CompanionRuntime.exe", "SimConnect.dll", "NAudio.Core.dll" };
            foreach (var name in names) File.WriteAllText(Path.Combine(directory, name), name + " fixture");
            var manifest = string.Join('\n', names.Select(name => name + "|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, name))))));
            Check(InstalledRuntimePayload.Resolve(root, new StringReader(manifest)) == Path.Combine(directory, names[0]), "Sidecar resolution changed the executable path");
            foreach (var bad in new[] { "", "../escape.dll|" + new string('0', 64), "C:escape.dll|" + new string('0', 64), manifest + "\n" + manifest, "CompanionRuntime.exe|invalid" })
            {
                try { InstalledRuntimePayload.Resolve(root, new StringReader(bad)); throw new InvalidOperationException("Invalid manifest accepted"); }
                catch (InvalidDataException) { }
            }
            File.AppendAllText(Path.Combine(directory, "NAudio.Core.dll"), "changed");
            try { InstalledRuntimePayload.Resolve(root, new StringReader(manifest)); throw new InvalidOperationException("Modified dependency accepted"); }
            catch (InvalidDataException) { }
            File.Delete(Path.Combine(directory, names[0]));
            try { InstalledRuntimePayload.Resolve(root, new StringReader(manifest)); throw new InvalidOperationException("Missing worker accepted"); }
            catch (FileNotFoundException) { }
            Check(File.ReadAllText(Path.Combine(directory, "NAudio.Core.dll")).EndsWith("changed", StringComparison.Ordinal), "Validation modified a dependency");
        }
        finally { Directory.Delete(root, true); }
    }
}
