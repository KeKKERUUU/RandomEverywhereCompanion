using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace HPGMissionCompanion
{
    // app-sounds.json SHA-256: 1752f218a0362223c50bcc76aa5f237ba1a2b33279700e840c50f02e2af41503
    // Metadata only; no network request or bundled audio is introduced here.
    internal sealed class NotificationManifestEntry
    {
        internal readonly long Size;
        internal readonly string Sha256;
        internal readonly bool Optional;
        internal NotificationManifestEntry(long size, string sha256, bool optional = false)
        { Size = size; Sha256 = sha256; Optional = optional; }
    }

    internal static class NotificationManifest
    {
        internal static readonly IReadOnlyDictionary<string, NotificationManifestEntry> Files =
            new Dictionary<string, NotificationManifestEntry>(StringComparer.OrdinalIgnoreCase)
            {
                { "AND.Inside.TabletAlarm2.wav", new NotificationManifestEntry(103734, "2605201698e64dc27f1a9787b026e77e924c61a6e90142ccd3051da50edb1eba") },
                { "AND.NEW.DISPATCH.wav", new NotificationManifestEntry(306748, "135b0dda462502f9a059ab46346fa1527e200e6ac8f62e3b57c64ea9bee2b23a") },
                { "AND.NEW.DISPATCH1.wav", new NotificationManifestEntry(551296, "810c1cc9e84cc00ff1c3e5d15f0255d05f7a3f45131233d6a653e3f4651a8984") },
                { "AND.NEW.DISPATCH2.wav", new NotificationManifestEntry(1604988, "5d0decdcbec07956225ef564686e1a0701d40b6f7a6847f13ade1ab7b800683e") },
                { "AND.NEW.DISPATCH3.wav", new NotificationManifestEntry(510492, "e05f8bc25ffd4028768234269f421b2eaea8d018b364216247dcd169c8bb5794") },
                { "AND.NEW.DISPATCH4.wav", new NotificationManifestEntry(1083716, "047017939fd81a3b9057c1517846214c5b33eb6563c7fb9e221a8eddc390491e") },
                { "AND.NEW.MSG.wav", new NotificationManifestEntry(147842, "8356f1b5743d941c67eaa7ec91b6c1c3a4dfcb33c50cacb70614a11542b04249") },
                { "AND.dead.wav", new NotificationManifestEntry(513736, "6ea4ee6e0f72c49761eefbb1598d2455dee5ef2c25421ba7ef9b470a6371c047") },
                { "stayngalive.wav", new NotificationManifestEntry(11091428, "c064beaab84cf662f4f7556c0236bb5dc993aa9538cfaa28bb0132cc9609165c", true) }
            };

        // The caller owns and cleans the temporary file on failure; never writes the active target.
        internal static void CopyVerified(string source, string temporary, NotificationManifestEntry entry)
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length != entry.Size) throw new InvalidDataException("Notification size differs from the published manifest.");
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { input.CopyTo(output); output.Flush(true); }
            }
            using (var input = File.OpenRead(temporary))
            using (var hash = SHA256.Create())
            {
                var actual = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "");
                if (input.Length != entry.Size || !actual.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Notification SHA-256 differs from the published manifest.");
            }
        }
    }
}
