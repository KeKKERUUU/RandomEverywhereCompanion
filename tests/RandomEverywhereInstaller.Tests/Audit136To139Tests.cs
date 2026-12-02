using System.Net;
using System.Text;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

// Issues 136-139 of the pre-stable audit.
internal static partial class Program
{
    private static void MalformedSchemaVersionsAreUnavailable()
    {
        foreach (var version in new[] { "1.1", "2147483648", "\"1\"", "null", "[1]" })
        {
            UpdateIndexService.ResetSharedForTests();
            using var index = new UpdateIndexService(new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent("{\"version\":" + version + ",\"updates\":{}}") })), new Uri("https://raw.test/ui-texts.json"));
            True(index.GetAsync(CancellationToken.None).GetAwaiter().GetResult() is null, "136 C01/C03: schema " + version + " gives an unavailable index through GetAsync, not an exception");
        }
        UpdateIndexService.ResetSharedForTests();
        using var good = new UpdateIndexService(new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(IndexFile(ValidUpdates)) })), new Uri("https://raw.test/ui-texts.json"));
        True(good.GetAsync(CancellationToken.None).GetAwaiter().GetResult()?.Mission is not null, "136 C02: schema 1 still parses");
        True(UpdateIndexService.Parse(Encoding.UTF8.GetBytes("{\"version\":2,\"updates\":{}}")) is null, "136 C02: an unknown integral version is still unavailable");
    }

    private static void InvalidLanguageFilesAreIsolated()
    {
        foreach (var bad in new[] { "{\"language\":42,\"texts\":{}}", "{\"language\":[],\"texts\":{}}", "{\"language\":\"IT\",\"texts\":[]}", "{\"language\":\"IT\",\"texts\":{\"a\":5}}",
            "{\"language\":\"IT\",\"name\":7,\"texts\":{}}", "[]", "42", "{\"language\":\"IT\"}", "{\"texts\":{}}", "{\"language\":{},\"texts\":{}}" })
        {
            try { MissionTextPatcher.ParseLanguageFile(bad); throw new InvalidOperationException("Accepted " + bad); }
            catch (InvalidDataException) { }
        }
        True(MissionTextPatcher.ParseLanguageFile("{\"language\":\"it\",\"name\":\"Italiano\",\"texts\":{\"a\":\"b\",\"n\":null}}") is { Language: "IT", Name: "Italiano" }, "137: a valid language file is still read");
        var root = Path.Combine(Path.GetTempPath(), "re-lang-" + Guid.NewGuid().ToString("N")[..8]);
        var shipped = Directory.CreateDirectory(Path.Combine(root, "uitexts")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(shipped, "DE.json"), "{\"language\":\"DE\",\"texts\":{\"a\":\"b\"}}");
            var damaged = Path.Combine(shipped, "IT.json");
            File.WriteAllText(damaged, "{\"language\":42,\"texts\":{}}");
            var service = new MissionTextService(Path.Combine(root, "data"));
            var found = service.Languages(shipped);
            True(found.Count == 1 && found[0].Language == "DE", "137 C02: a corrupt optional file does not hide the valid languages");
            True(File.ReadAllText(damaged) == "{\"language\":42,\"texts\":{}}", "137 C04: the user file is not touched");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void NullVersionRecordsAreUnknown()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-ver-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var texts = new MissionTextService(Path.Combine(root, "data"));
            Directory.CreateDirectory(texts.LanguagesFolder);
            var itPath = Path.Combine(texts.LanguagesFolder, "IT.json");
            var dePath = Path.Combine(texts.LanguagesFolder, "DE.json");
            File.WriteAllText(itPath, "{\"language\":\"IT\",\"texts\":{\"a\":\"vecchio\"}}");
            File.WriteAllText(dePath, "{\"language\":\"DE\",\"texts\":{\"a\":\"alt\"}}");
            var deHash = MissionTextLanguageUpdateService.ContentHash(File.ReadAllBytes(dePath));
            var versions = Path.Combine(texts.LanguagesFolder, "versions.json");
            using var service = new MissionTextLanguageUpdateService(texts, new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.NotFound))));
            var index = new UpdateIndex(null, null, [new UpdateIndexLanguage("IT", "IT.json", 10, new string('a', 64), 1, "170.2"), new UpdateIndexLanguage("DE", "DE.json", 10, new string('b', 64), 1, "170.3")]);
            foreach (var record in new[] { "{\"IT\":null}", "{\"IT\":[]}", "{\"IT\":[null,null]}", "{\"IT\":[\"x\"]}", "{\"IT\":[\"x\",\"y\",\"z\"]}" })
            {
                File.WriteAllText(versions, record);
                var list = service.Versions(index, Path.Combine(root, "none"));
                True(list.Count == 2 && list.All(item => item.Installed.Length == 0), "138 C01/C02: " + record + " gives unknown versions for every row and keeps all rows");
                True(service.Pending(index, Path.Combine(root, "none")).Count == 2, "138 C02: Pending does not throw and keeps both languages");
            }
            File.WriteAllText(versions, "{\"DE\":[\"" + deHash + "\",\"170.1\"],\"IT\":null}");
            True(service.Versions(index, Path.Combine(root, "none")).Single(item => item.Code == "DE").Installed == "170.1", "138 C03: a valid record stays bound to its content hash");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RetitleChangesOnlyTheRootIdentity()
    {
        static string Run(string json, string language = "it") => Encoding.UTF8.GetString(MissionTextService.Retitle(Encoding.UTF8.GetBytes(json), language));
        True(Run("{\"nested\":{\"id\":\"child\",\"title\":\"Nested\"},\"title\":\"HEMS\",\"id\":\"HEMSRandE\"}") == "{\"nested\":{\"id\":\"child\",\"title\":\"Nested\"},\"title\":\"IT HEMS\",\"id\":\"HEMSRandEIT\"}",
            "139 C01/C02: nested id and title before the root ones stay byte-identical");
        True(Run("{ \"id\" : \"A\" ,\n \"title\"\t:\t\"B\", \"list\":[{\"id\":\"x\",\"title\":\"y\"}], \"deep\":{\"a\":{\"id\":\"z\"}} }") == "{ \"id\" : \"AIT\" ,\n \"title\"\t:\t\"IT B\", \"list\":[{\"id\":\"x\",\"title\":\"y\"}], \"deep\":{\"a\":{\"id\":\"z\"}} }",
            "139 C01: whitespace, arrays and deeper objects do not matter");
        True(Run("{\"title\":\"Say \\\"hi\\\"\",\"id\":\"a\\\\b\"}", "de") == "{\"title\":\"DE Say \\\"hi\\\"\",\"id\":\"a\\\\bDE\"}", "139 C03: escaped strings are handled");
        True(Run("{\"title\":\"Mission\",\"id\":\"RE\",\"x\":{\"id\":\"n\",\"title\":\"t\"}}") == "{\"title\":\"IT Mission\",\"id\":\"REIT\",\"x\":{\"id\":\"n\",\"title\":\"t\"}}", "139 C03: root-first scripts behave as before");
        True(Run("{\"nested\":{\"title\":\"only nested\"}}") == "{\"nested\":{\"title\":\"only nested\"}}", "139: a script without root identity is left alone");
        var bom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"title\":\"A\",\"id\":\"b\"}")).ToArray();
        True(Encoding.UTF8.GetString(MissionTextService.Retitle(bom, "fr")) == "\uFEFF{\"title\":\"FR A\",\"id\":\"bFR\"}", "139: a BOM is kept");
    }
}
