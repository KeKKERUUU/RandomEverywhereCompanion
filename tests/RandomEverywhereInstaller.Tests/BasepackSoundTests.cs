using System.Net;
using System.Text;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private sealed class StubHandler(Func<string, byte[]?> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = respond(request.RequestUri!.ToString());
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    private static string GitBlob(byte[] data)
    {
        var path = Path.GetTempFileName();
        try { File.WriteAllBytes(path, data); return BasepackSoundUpdateService.BlobSha(path); }
        finally { File.Delete(path); }
    }
    private static void BasepackSoundUpdateFollowsTheRepository()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var probe = Path.Combine(root, "probe.txt"); File.WriteAllText(probe, "hello\n");
            Equal("ce013625030ba8dba906f756967f9e9ca394464a", BasepackSoundUpdateService.BlobSha(probe));

            var fresh = Encoding.ASCII.GetBytes("brand new crash sound"); var changed = Encoding.ASCII.GetBytes("new version of an old sound"); var same = Encoding.ASCII.GetBytes("untouched");
            var tree = "{\"sha\":\"abc123\",\"truncated\":false,\"tree\":[" +
                "{\"path\":\"sound/AND.crash.1.wav\",\"type\":\"blob\",\"size\":" + fresh.Length + ",\"sha\":\"" + GitBlob(fresh) + "\"}," +
                "{\"path\":\"sound/old.wav\",\"type\":\"blob\",\"size\":" + changed.Length + ",\"sha\":\"" + GitBlob(changed) + "\"}," +
                "{\"path\":\"sound/same.wav\",\"type\":\"blob\",\"size\":" + same.Length + ",\"sha\":\"" + GitBlob(same) + "\"}," +
                "{\"path\":\"sound/notes.txt\",\"type\":\"blob\",\"size\":1,\"sha\":\"x\"},{\"path\":\"tools/x.wav\",\"type\":\"blob\",\"size\":1,\"sha\":\"x\"}]}";
            var community = Path.Combine(root, "community");
            var sound = Path.Combine(community, MissionSoundCheck.PackFolder, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
            Directory.CreateDirectory(sound);
            File.WriteAllText(Path.Combine(sound, "SoundMappings.xml"), "<SoundList/>");
            File.WriteAllBytes(Path.Combine(sound, "old.wav"), Encoding.ASCII.GetBytes("old bytes"));
            File.WriteAllBytes(Path.Combine(sound, "same.wav"), same);
            File.WriteAllText(Path.Combine(community, MissionSoundCheck.PackFolder, "layout.json"), "{\"content\":[]}");
            File.WriteAllText(Path.Combine(community, MissionSoundCheck.PackFolder, "manifest.json"), "{\"total_package_size\":\"00000000000000000000\"}");
            var served = new Dictionary<string, byte[]> { ["AND.crash.1.wav"] = fresh, ["old.wav"] = changed };
            var commit = new string('a', 40);
            var rawPrefix = "https://raw.test/" + commit + "/sound/";
            using var client = new HttpClient(new StubHandler(url =>
                url == "https://commit.test/" ? Encoding.UTF8.GetBytes("{\"sha\":\"" + commit + "\"}") :
                url == "https://tree.test/" + commit ? Encoding.UTF8.GetBytes(tree) :
                url.StartsWith(rawPrefix, StringComparison.Ordinal) && served.TryGetValue(Uri.UnescapeDataString(url[rawPrefix.Length..]), out var data) ? data : null));
            var service = new BasepackSoundUpdateService(client, "https://tree.test/{commit}", "https://raw.test/", "https://commit.test/") { SimulatorRunning = () => false };
            var plan = service.PlanAsync(community, CancellationToken.None).GetAwaiter().GetResult();
            Equal(commit, plan.Commit); // The tree's abc123 identity is not a raw-content revision.
            True(plan.Missing.Select(file => file.Name).SequenceEqual(["AND.crash.1.wav"]) && plan.Changed.Select(file => file.Name).SequenceEqual(["old.wav"]), "The plan lists the new and the changed wav files and ignores everything else");

            served["AND.crash.1.wav"] = Encoding.ASCII.GetBytes("tampered download!!");
            var rejected = false;
            try { service.ApplyAsync(community, plan, Path.Combine(root, "backups"), Path.Combine(root, "data"), true, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { rejected = true; }
            True(rejected && !File.Exists(Path.Combine(sound, "AND.crash.1.wav")) && File.ReadAllText(Path.Combine(sound, "old.wav")) == "old bytes", "A download that does not match the repository changes nothing");

            served["AND.crash.1.wav"] = fresh;
            var result = service.ApplyAsync(community, plan, Path.Combine(root, "backups"), Path.Combine(root, "data"), true, CancellationToken.None).GetAwaiter().GetResult();
            True(result.Added == 1 && result.Replaced == 1 && File.Exists(result.BackupPath!), "New files are added, changed ones replaced after a backup");
            True(File.ReadAllBytes(Path.Combine(sound, "old.wav")).SequenceEqual(changed) && File.ReadAllBytes(Path.Combine(sound, "AND.crash.1.wav")).SequenceEqual(fresh), "The installed files equal the repository");
            True(service.PlanAsync(community, CancellationToken.None).GetAwaiter().GetResult().Count == 0, "A second check finds nothing to do");
            True(File.ReadAllText(Path.Combine(community, MissionSoundCheck.PackFolder, "layout.json")).Contains("AND.crash.1.wav", StringComparison.Ordinal), "layout.json lists the new sound");
        }
        finally { Directory.Delete(root, true); }
    }
}
