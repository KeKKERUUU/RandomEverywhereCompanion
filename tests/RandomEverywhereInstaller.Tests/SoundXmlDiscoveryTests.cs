using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SoundXmlDiscovery()
    {
        var root = CreateTemporaryDirectory();
        var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
        var linked = Path.Combine(community, "linked-pack");
        var nested = Path.Combine(community, "nested-pack", "SimObjects");
        string? readOnly = null;
        string Make(string package, string aircraft)
        {
            var folder = Directory.CreateDirectory(Path.Combine(package, "SimObjects", "Airplanes", aircraft, "Sound")).FullName;
            File.WriteAllText(Path.Combine(package, "layout.json"), "{}");
            var file = Path.Combine(folder, "sound.xml");
            File.WriteAllText(file, "<SoundInfo><SimVarSounds/></SoundInfo>");
            return file;
        }
        try
        {
            var regular = Make(Path.Combine(community, "base"), "hpg-airbus-h145-ems");
            Make(Path.Combine(community, "civ"), "hpg-airbus-h145-civ");
            var outside = Path.Combine(root, "external");
            var external = Make(outside, "hpg-airbus-h145-ems");
            Make(Path.Combine(community, "unrelated"), "another-aircraft");
            CreateTestJunction(linked, outside);
            Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
            CreateTestJunction(nested, Path.Combine(outside, "SimObjects"));
            readOnly = Make(Path.Combine(community, "readonly"), "hpg-airbus-h145-ems");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            var found = SoundXmlTargetDiscovery.Discover(community, CancellationToken.None);
            Equal(2, found.Files.Count);
            True(found.Files.Any(f => f.SoundFile == regular) && found.Files.Any(f => f.SoundFile == external), "Normal or linked target not discovered.");
            True(found.Files.All(f => !f.SoundFile.Contains("civ", StringComparison.Ordinal)), "A non-EMS variant was selected.");
            True(found.Warnings.Any(w => w.Contains("nested-pack", StringComparison.Ordinal)) && found.Warnings.Any(w => w.Contains("readonly", StringComparison.Ordinal)), "Excluded targets lack warnings.");
            var target = found.Files.Single(f => f.SoundFile == external);
            True(target.StillAuthorizes(external) && target.StillAuthorizes(target.LayoutFile), "Pinned target rejected.");
            False(target.StillAuthorizes(Path.Combine(outside, "other.xml")), "Arbitrary linked-package file authorized.");
            var replacement = Path.Combine(root, "replacement");
            var otherFile = Make(replacement, "hpg-airbus-h145-ems");
            var data = Path.Combine(root, "data");
            var expected = Infrastructure.Installer.PackageIntegrityOverrides.Describe(community, external, "applied"u8.ToArray());
            var receipt = new SoundXmlPatchTransaction.Receipt(community, 1, [expected]);
            try
            {
                SoundXmlPatchTransaction.Apply(data, [new(external, SoundXmlPatchTransaction.Hash(File.ReadAllBytes(external)), "applied"u8.ToArray())],
                    target.StillAuthorizes, () => false, CancellationToken.None, _ =>
                    {
                        Directory.Delete(linked);
                        CreateTestJunction(linked, replacement);
                    }, receipt);
                throw new InvalidOperationException("Retargeted sound patch was committed.");
            }
            catch (Core.Installer.PackagePathException e) { CheckTargetChange(e, linked, outside, replacement); }
            try { target.StillAuthorizes(external); throw new InvalidOperationException("Retargeted junction retained write authority."); }
            catch (Core.Installer.PackagePathException e) { CheckTargetChange(e, linked, outside, replacement); }
            var pending = SoundXmlPatchTransaction.Pending(data).Single();
            try { SoundXmlPatchTransaction.Recover(pending, target.StillAuthorizes, () => false, community); throw new InvalidOperationException("Retargeted recovery was accepted."); }
            catch (Core.Installer.PackagePathException e) { CheckTargetChange(e, linked, outside, replacement); }
            Equal("<SoundInfo><SimVarSounds/></SoundInfo>", File.ReadAllText(otherFile));
            Directory.Delete(linked); CreateTestJunction(linked, outside);
            SoundXmlPatchTransaction.Recover(pending, target.StillAuthorizes, () => false, community);
            Equal("<SoundInfo><SimVarSounds/></SoundInfo>", File.ReadAllText(external));
        }
        finally
        {
            if (readOnly is not null && File.Exists(readOnly)) File.SetAttributes(readOnly, FileAttributes.Normal);
            foreach (var link in new[] { linked, nested }) if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }
}
