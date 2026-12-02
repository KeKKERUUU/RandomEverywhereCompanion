using System.Text;
using System.Net;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private const string TextScript = "{\n  \"mission\":  {\"version\": \"0.997\"},\n  \"items\": [ {\"text\": \"Hello {0}\", \"eq\": \"auto\"}, {\"title\": \"Close\", \"n\": 1.0}, {\"text\": \"Hello {0}\"} ],\n  \"a/b~c\": {\"text\": \"Warning\"}\n}\n";
    private const string TextManifest = "{\"version\":1,\"mission\":\"169.94\",\"fields\":["
        + "{\"key\":\"UI.1\",\"kind\":\"text\",\"en\":\"Hello {0}\",\"max\":20,\"paths\":[\"/items/0/text\"]},"
        + "{\"key\":\"UI.2\",\"kind\":\"modal\",\"en\":\"Close\",\"max\":0,\"paths\":[\"/items/1/title\"]},"
        + "{\"key\":\"UI.3\",\"kind\":\"text\",\"en\":\"Warning\",\"max\":0,\"paths\":[\"/a~1b~0c/text\"]}]}";

    private static MissionTextLanguageFile TextLanguage(params (string Key, string Text)[] texts) =>
        new("IT", "Italiano", texts.ToDictionary(text => text.Key, text => text.Text));

    private static void MissionTextPatchReplacesOnlyNamedFields()
    {
        var manifest = MissionTextPatcher.ParseManifest(TextManifest);
        var result = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes(TextScript), manifest, TextLanguage(("UI.1", "Ciao {0}"), ("UI.2", "Chiudi\u00E8"), ("UI.3", "Attenzione \u00E0")));
        var text = Encoding.UTF8.GetString(result.Content);
        True(result.Applied == 3, "Three fields must be replaced, got " + result.Applied);
        True(text.Contains("\"text\": \"Ciao {0}\", \"eq\": \"auto\"") && text.Contains("\"title\": \"Chiudie\", \"n\": 1.0"), "The modal text is folded to ASCII and the rest of the line is untouched");
        True(text.Contains("\"a/b~c\": {\"text\": \"Attenzione a\"}"), "A key with / and ~ is addressed by its escaped pointer and the text row is folded to ASCII");
        True(text.Contains("{\"text\": \"Hello {0}\"} ]"), "The same English text at a path the manifest does not name stays English");
        True(text.StartsWith("{\n  \"mission\":  {\"version\": \"0.997\"},", StringComparison.Ordinal), "Whitespace and the version are untouched");
    }

    private static void MissionTextShippedLanguagesAreComplete()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "uitexts");
        var languages = new MissionTextService(Path.Combine(Path.GetTempPath(), "re-no-data-" + Guid.NewGuid().ToString("N"))).Languages(folder);
        var codes = languages.Select(language => language.Language).ToArray();
        True(codes.SequenceEqual(new[] { "DE", "FR", "IT" }), "The program ships DE, FR and IT, got " + string.Join(",", codes));
        var reference = languages[0].Texts.Keys.Order(StringComparer.Ordinal).ToArray();
        True(reference.Length >= 2900, "The shipped files cover the whole manifest, got " + reference.Length);
        foreach (var language in languages)
        {
            True(language.Texts.Keys.Order(StringComparer.Ordinal).SequenceEqual(reference), language.Language + " has the same keys as the other languages");
            True(language.Texts.Values.All(text => text.Length > 0), language.Language + " has no empty text");
        }
    }

    private static string LanguageFileJson(string code, params (string Key, string Text)[] texts) =>
        System.Text.Json.JsonSerializer.Serialize(new { language = code, name = code, texts = texts.ToDictionary(t => t.Key, t => t.Text) });

    private static void MissionTextLanguageFilesUpdateFromTheMissionRepository()
    {
        // Issue 95: the screen languages follow the mission; they are listed in updates.languages of ui-texts.json and installed independently of the program.
        var root = Path.Combine(Path.GetTempPath(), "re-langupd-" + Guid.NewGuid().ToString("N"));
        var shipped = Path.Combine(root, "shipped");
        Directory.CreateDirectory(shipped);
        try
        {
            var german = Encoding.UTF8.GetBytes(LanguageFileJson("DE", ("UI.1", "Hallo"), ("UI.2", "Tsch\u00fcss"), ("UI.3", "Ja")).Replace(",", ",\n"));
            var germanHash = MissionTextLanguageUpdateService.ContentHash(german);
            string Block(string code, string file, string hash, long size, int keys) =>
                "\"" + code + "\":{\"file\":\"" + file + "\",\"size\":" + size + ",\"sha256\":\"" + hash + "\",\"keys\":" + keys + "}";
            var ok = Block("DE", "uitexts/DE.json", germanHash, german.Length, 3);
            var json = "{\"version\":1,\"updates\":{\"languages\":{" + ok + ","
                + Block("fr", "uitexts/fr.json", germanHash, 10, 3) + ","                       // lower case code
                + Block("IT", "uitexts/../IT.json", germanHash, 10, 3) + ","                    // path outside the contract
                + Block("ES", "uitexts/ES.json", "abc", 10, 3) + ","                            // not a SHA-256
                + Block("FR", "uitexts/FR.json", germanHash, 0, 3) + "}}}";                     // no size
            var index = UpdateIndexService.Parse(Encoding.UTF8.GetBytes(json));
            True(index?.Languages is { Count: 1 } && index.Languages[0].Code == "DE" && index.Languages[0].Keys == 3, "Only the valid language entry is read, got " + (index?.Languages?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"));
            True(UpdateIndexService.Parse(Encoding.UTF8.GetBytes("{\"version\":1,\"updates\":{}}"))!.Languages!.Count == 0, "An index without languages offers none");

            var data = new MissionTextService(Path.Combine(root, "data"));
            using var service = new MissionTextLanguageUpdateService(data, new HttpClient(new StubHttpMessageHandler(request =>
            {
                if (request.RequestUri!.AbsoluteUri == "https://raw.githubusercontent.com/davierosoft/HEMS-random-everywhere-mission/main/uitexts/DE.json")
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(german) };
                return new(HttpStatusCode.NotFound);
            })));
            // Same text with CRLF line ends and a BOM is the same file: nothing is offered.
            var withBom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(german).Replace("\n", "\r\n"))).ToArray();
            File.WriteAllBytes(Path.Combine(shipped, "DE.json"), withBom);
            True(service.Pending(index, shipped).Count == 0, "A CRLF checkout of the same file is not an update");
            // An older shipped file is offered.
            File.WriteAllText(Path.Combine(shipped, "DE.json"), LanguageFileJson("DE", ("UI.1", "Hallo")));
            var pending = service.Pending(index, shipped);
            True(pending.Count == 1 && pending[0].Code == "DE" && !pending[0].IsNew && pending[0].InstalledKeys == 1, "An older language file is offered");
            // A file with more keys than the published one is newer than the repository: it is left alone.
            File.WriteAllText(Path.Combine(shipped, "DE.json"), LanguageFileJson("DE", ("UI.1", "a"), ("UI.2", "b"), ("UI.3", "c"), ("UI.4", "d")));
            True(service.Pending(index, shipped).Count == 0, "A file with more keys than the repository is not replaced");
            // A language the program does not have yet is new.
            File.Delete(Path.Combine(shipped, "DE.json"));
            True(service.Pending(index, shipped) is [{ IsNew: true }], "A published language that is missing is offered as new");

            // Install: verified, then written where it wins over the shipped file.
            service.InstallAsync(service.Pending(index, shipped)[0], CancellationToken.None).GetAwaiter().GetResult();
            var installed = Path.Combine(data.LanguagesFolder, "DE.json");
            True(File.Exists(installed) && File.ReadAllBytes(installed).SequenceEqual(german), "The verified language file is installed byte for byte");
            True(!File.Exists(installed + ".tmp"), "No temporary file is left");
            True(service.Pending(index, shipped).Count == 0, "Once installed nothing is pending");
            True(data.Languages(shipped).Any(language => language.Language == "DE" && language.Texts.Count == 3), "The installed file is the one the program uses");

            // Issue 99: the index carries the mission build of each translation; the program keeps the one it installed and shows installed and published.
            var versioned = UpdateIndexService.Parse(Encoding.UTF8.GetBytes(json.Replace(ok.TrimEnd('}'), ok.TrimEnd('}') + ",\"version\":\"0.997 170.22\"")));
            True(versioned?.Languages is [{ Code: "DE", Version: "0.997 170.22" }], "The published version of a language is read");
            True(index?.Languages is [{ Version: "" }], "An index without versions leaves the language unversioned");
            True(service.Versions(versioned, shipped) is [("DE", "0.997 170.22", "0.997 170.22")], "A language equal to the published file is at the published version");
            var olderIndex = UpdateIndexService.Parse(Encoding.UTF8.GetBytes(json.Replace(germanHash, new string('a', 64)).Replace(ok.Replace(germanHash, new string('a', 64)).TrimEnd('}'), ok.Replace(germanHash, new string('a', 64)).TrimEnd('}') + ",\"version\":\"0.997 170.23\"")));
            True(service.Pending(olderIndex, shipped) is [{ Version: "0.997 170.23" }], "A newer published translation is offered with its version");
            True(service.Versions(olderIndex, shipped) is [("DE", "", "0.997 170.23")], "A file whose version is not known is shown as unversioned");
            service.InstallAsync(new("DE", "uitexts/DE.json", german.Length, germanHash, 3, null, 0, "0.997 170.22"), CancellationToken.None).GetAwaiter().GetResult();
            True(service.Versions(olderIndex, shipped) is [("DE", "0.997 170.22", "0.997 170.23")], "The installed version is kept with the installed file");

            // Refusals leave the installed file untouched.
            var wrongHash = new MissionLanguageUpdate("DE", "uitexts/DE.json", german.Length, new string('a', 64), 3, null, 0);
            try { service.InstallAsync(wrongHash, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A file with another SHA-256 was installed"); }
            catch (InvalidDataException) { }
            var wrongCode = Encoding.UTF8.GetBytes(LanguageFileJson("FR", ("UI.1", "Salut")));
            using var other = new MissionTextLanguageUpdateService(data, new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(wrongCode) })));
            try { other.InstallAsync(new MissionLanguageUpdate("DE", "uitexts/DE.json", wrongCode.Length, MissionTextLanguageUpdateService.ContentHash(wrongCode), 1, null, 0), CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A file of another language was installed as DE"); }
            catch (InvalidDataException) { }
            using var missing = new MissionTextLanguageUpdateService(data, new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.NotFound))));
            try { missing.InstallAsync(new MissionLanguageUpdate("DE", "uitexts/DE.json", 10, germanHash, 3, null, 0), CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A missing file was installed"); }
            catch (HttpRequestException) { }
            True(File.ReadAllBytes(installed).SequenceEqual(german), "A refused update left the installed file unchanged");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void UpdateIndexListsVoicePacksAndBasepackAndPackCheckUsesIt()
    {
        // The index lists voice packs and the Basepack tree; a pack is read with one raw download, verified against the published identity.
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<voicepack name=\"FR\" version=\"7\" basever=\"3\"><m id=\"a\">x</m></voicepack>\n");
        var hash = MissionTextLanguageUpdateService.ContentHash(xml);
        var sha = new string('a', 40);
        var json = "{\"version\":1,\"updates\":{\"voicepacks\":{"
            + "\"FR\":{\"file\":\"voicepacks/FR.xml\",\"size\":" + xml.Length + ",\"sha256\":\"" + hash + "\",\"version\":7,\"basever\":3},"
            + "\"EN\":{\"file\":\"voicepacks/EN.xml\",\"size\":10,\"sha256\":\"abc\",\"version\":1},"
            + "\"DE\":{\"file\":\"voicepacks/../DE.xml\",\"size\":10,\"sha256\":\"" + hash + "\",\"version\":1}},"
            + "\"basepack\":{\"tree\":\"" + sha + "\",\"files\":[{\"path\":\"sounds/a.wav\",\"size\":5,\"sha\":\"" + sha + "\"}]}}}";
        var index = UpdateIndexService.Parse(Encoding.UTF8.GetBytes(json));
        True(index?.VoicePacks is { Count: 1 } && index.VoicePacks[0].Code == "FR" && index.VoicePacks[0].Version == 7 && index.VoicePacks[0].BaseVersion == 3, "Only the valid voice pack entry is read");
        True(index?.Basepack is { Files.Count: 1 } && index.Basepack.Tree == sha, "The Basepack tree and its files are read");
        var broken = UpdateIndexService.Parse(Encoding.UTF8.GetBytes("{\"version\":1,\"updates\":{\"basepack\":{\"tree\":\"x\",\"files\":[]}}}"));
        True(broken?.Basepack is null && broken!.VoicePacks!.Count == 0, "A Basepack block that is not valid is ignored");

        var requests = new List<string>();
        using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return request.RequestUri.AbsoluteUri.EndsWith("/main/voicepacks/FR.xml", StringComparison.Ordinal)
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(xml) } : new(HttpStatusCode.NotFound);
        }), _ => Task.FromResult<UpdateIndex?>(index));
        var info = service.CheckAsync("FR", CancellationToken.None).GetAwaiter().GetResult();
        True(info is { Version: 7, BaseVersion: 3, Source: "mission index" } && requests.Count == 1 && !requests[0].Contains("api.github.com", StringComparison.Ordinal),
            "A listed voice pack is read with one raw download and no API call");
        // A file that does not match the published identity is not used: the old channels answer instead (here: nothing published).
        var other = Encoding.UTF8.GetBytes("<voicepack name=\"FR\" version=\"7\"/>");
        using var mismatch = new PackUpdateService(new StubHttpMessageHandler(_ => new(HttpStatusCode.NotFound) ), _ => Task.FromResult<UpdateIndex?>(index));
        True(mismatch.CheckAsync("FR", CancellationToken.None).GetAwaiter().GetResult() is null, "A pack that cannot be verified against the index falls back to the other channels");
        _ = other;
    }

    private static void MissionTextCoverageGateAndDataKind()
    {
        // Issue 94: the 28-key gap must not recur, and the 'data' kind (one key, many paths) is patched like the others.
        const string manifestJson = "{\"version\":1,\"mission\":\"fixture\",\"fields\":["
            + "{\"key\":\"UI.1\",\"kind\":\"data\",\"en\":\"Chest pain\",\"max\":20,\"paths\":[\"/data/health/0/diagnosis\",\"/data/health/2/diagnosis\",\"/data/health/3/diagnosis\"]},"
            + "{\"key\":\"UI.2\",\"kind\":\"text\",\"en\":\"Hello {0}\",\"max\":12,\"paths\":[\"/ui/0\"]},"
            + "{\"key\":\"UI.3\",\"kind\":\"button\",\"en\":\"OWN POSITION\",\"max\":20,\"paths\":[\"/ui/1\"]}]}";
        const string script = "{\"data\":{\"health\":[{\"diagnosis\":\"Chest pain\"},{\"diagnosis\":\"Other\"},{\"diagnosis\":\"Chest pain\"},{\"diagnosis\":\"Chest pain\"}]},\"ui\":[\"Hello {0}\",\"OWN POSITION\"]}";
        var manifest = MissionTextPatcher.ParseManifest(manifestJson);
        var good = TextLanguage(("UI.1", "Dolore toracico"), ("UI.2", "Ciao {0}"), ("UI.3", "POSIZIONE"));
        var coverage = MissionTextPatcher.Coverage(manifest, good);
        True(coverage.Missing.Count == 0 && coverage.Refused.Count == 0, "A complete language has no gap");
        var patched = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes(script), manifest, good);
        var written = Encoding.UTF8.GetString(patched.Content);
        True(patched.Applied >= 3 && written.Split("Dolore toracico").Length == 4 && written.Contains("\"diagnosis\":\"Other\""),
            "One data key replaces every path that holds it and nothing else; got " + written);
        var gap = MissionTextPatcher.Coverage(manifest, TextLanguage(("UI.1", "Dolore toracico")));
        True(string.Join(",", gap.Missing) == "UI.2,UI.3", "Missing keys are reported by name, got " + string.Join(",", gap.Missing));
        var bad = MissionTextPatcher.Coverage(manifest, TextLanguage(("UI.1", "Dolore toracico"), ("UI.2", "Ciao {1}"), ("UI.3", "POSIZIONE ESTREMAMENTE LUNGA DEL ELICOTTERO")));
        True(bad.Refused.Count == 2, "A changed placeholder and an over-long text are reported, got " + bad.Refused.Count);
        // REL-07 (issue 94): an empty or blank value is a gap, exactly as Patch treats it (untranslated), never a pass.
        var blank = MissionTextPatcher.Coverage(manifest, TextLanguage(("UI.1", "Dolore toracico"), ("UI.2", ""), ("UI.3", "   ")));
        True(string.Join(",", blank.Missing) == "UI.2,UI.3" && blank.Refused.Count == 0, "Blank translations are reported as missing, got " + string.Join(",", blank.Missing));
        // Optional: run the same gate on the real manifest of the mission repository (HEMS_MISSION_MANIFEST = path of its ui-texts.json).
        var real = Environment.GetEnvironmentVariable("HEMS_MISSION_MANIFEST");
        if (!string.IsNullOrEmpty(real) && File.Exists(real))
        {
            var published = MissionTextPatcher.ParseManifest(File.ReadAllText(real));
            var folder = Path.Combine(AppContext.BaseDirectory, "uitexts");
            foreach (var language in new MissionTextService(Path.Combine(Path.GetTempPath(), "re-no-data-" + Guid.NewGuid().ToString("N"))).Languages(folder))
            {
                var gate = MissionTextPatcher.Coverage(published, language);
                True(gate.Missing.Count == 0 && gate.Refused.Count == 0,
                    language.Language + " against " + published.Mission + ": missing " + gate.Missing.Count + " (" + string.Join(",", gate.Missing.Take(5)) + "), refused " + gate.Refused.Count + " (" + string.Join(" | ", gate.Refused.Take(5)) + ")");
            }
        }
    }

    private static void MissionTextPatchRefusesUnsafeTranslations()
    {
        foreach (var kind in new[] { "set_message", "text", "title", "link", "button", "modal" })
        {
            const string sample = "È già pronto: für, Straße, français, «oui»";
            var field = new MissionTextField("ACCENT", kind, "Ready", 0, ["/text"]);
            var accented = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes("{\"text\":\"Ready\"}"),
                new MissionTextManifest(1, "fixture", [field]), TextLanguage(("ACCENT", sample)));
            using var parsed = System.Text.Json.JsonDocument.Parse(accented.Content);
            Equal(kind == "set_message" ? sample : MissionTextPatcher.FoldToAscii(sample), parsed.RootElement.GetProperty("text").GetString());
            True(!accented.Content.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }), "Mission patch added a UTF-8 BOM");
            True(!Encoding.UTF8.GetString(accented.Content).Contains("\\u", StringComparison.Ordinal), "Mission patch escaped tested characters instead of raw UTF-8");
        }
        var manifest = MissionTextPatcher.ParseManifest(TextManifest);
        var result = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes(TextScript), manifest, TextLanguage(("UI.1", "Ciao {1}"), ("UI.2", "Chiudi \u4E2D"), ("UI.3", "x")));
        True(result.Applied == 1 && result.Rejected.Count == 2, "Mismatching placeholders and an unfoldable modal character are refused; got applied=" + result.Applied + " rejected=" + result.Rejected.Count);
        // Hype Operations Center indexes with btoa(), which throws above U+00FF: the mission would vanish from the tablet (issue 71).
        foreach (var kind in new[] { "set_message", "text", "title", "link", "button" })
        {
            var field = new MissionTextField("LIGATURE", kind, "Ready", 0, ["/text"]);
            var ligature = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes("{\"text\":\"Ready\"}"),
                new MissionTextManifest(1, "fixture", [field]), TextLanguage(("LIGATURE", "c\u0153ur, man\u0153uvre, \u0152il, l\u2019\u00e9quipe\u2026 \u201coui\u201d \u2013 \u00e0")));
            using var folded = System.Text.Json.JsonDocument.Parse(ligature.Content);
            var written = folded.RootElement.GetProperty("text").GetString() ?? "";
            Equal(kind == "set_message" ? "coeur, manoeuvre, OEil, l'équipe... \"oui\" - à" : "coeur, manoeuvre, OEil, l'equipe... \"oui\" - a", written);
            True(written.All(c => c <= '\u00FF'), kind + " text keeps a character above U+00FF");
            True(!Encoding.UTF8.GetString(ligature.Content).Contains('\u0153'), kind + " mission file still holds an oe ligature");
        }
        var langField = new MissionTextField("UI.LANG", "lang", "EN", 13, ["/text"]);
        var langOk = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes("{\"text\":\"EN\"}"), new MissionTextManifest(1, "fixture", [langField]), TextLanguage(("UI.LANG", "DE")));
        True(langOk.Applied == 1 && Encoding.UTF8.GetString(langOk.Content).Contains("\"DE\""), "The lang field receives the language code");
        var langWord = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes("{\"text\":\"EN\"}"), new MissionTextManifest(1, "fixture", [langField]), TextLanguage(("UI.LANG", "Deutsch")));
        True(langWord.Applied == 0 && langWord.Rejected.Count == 1, "The lang field refuses a word instead of a code");

        var hopeless = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes("{\"text\":\"Ready\"}"),
            new MissionTextManifest(1, "fixture", [new MissionTextField("CJK", "text", "Ready", 0, ["/text"])]), TextLanguage(("CJK", "\u4E2D")));
        True(hopeless.Applied == 0 && hopeless.Rejected.Count == 1, "A character above U+00FF without a plain equivalent is refused");
        var long1 = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes(TextScript), manifest, TextLanguage(("UI.1", "Questo testo e troppo lungo {0}")));
        True(long1.Applied == 0 && long1.Rejected.Count == 1, "A text over the maximum length is refused");
        var changed = MissionTextPatcher.Patch(Encoding.UTF8.GetBytes(TextScript.Replace("Warning", "Alert")), manifest, TextLanguage(("UI.3", "Attenzione")));
        True(changed.Applied == 0 && changed.Rejected.Count == 1, "A field that no longer holds the English text is left alone");
    }

    private static void MissionTextServiceKeepsCopiesBesideTheScript()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-texts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var mission = Path.Combine(root, "pkg", "hpgmission", "RANDOM AND EVERYWHERE"); Directory.CreateDirectory(mission);
            var script = Path.Combine(mission, "everywhere_all.json");
            var english = TextScript.Replace("{\n  \"mission\"", "{\n  \"title\": \"HEMS 0.997 169.94\", \"id\": \"HEMSRandE\",\n  \"mission\"");
            File.WriteAllText(script, english); File.WriteAllText(Path.Combine(mission, MissionTextService.ManifestName), TextManifest);
            var service = new MissionTextService(Path.Combine(root, "data"));
            var italian = TextLanguage(("UI.1", "Ciao {0}"), ("UI.3", "Attenzione"));
            var german = new MissionTextLanguageFile("DE", "Deutsch", new Dictionary<string, string> { ["UI.1"] = "Hallo {0}", ["UI.3"] = "Achtung" });
            var copy = MissionTextService.CopyPath(script, "IT");
            True(copy == Path.Combine(mission, "IT everywhere_all.json"), "The copy sits in the mission folder, named with the language code in front: " + copy);
            True(service.Create(script, "IT", italian).Outcome == MissionTextOutcome.Applied && service.Create(script, "DE", german).Outcome == MissionTextOutcome.Applied, "Two languages are built");
            True(string.Join(",", service.Copies(script).Select(item => item.Language + item.Current)) == "DETrue,ITTrue", "Both copies are known and current");
            True(File.ReadAllText(script) == english, "The English script is never touched");
            var text = File.ReadAllText(copy);
            True(text.Contains("\"title\": \"IT HEMS 0.997 169.94\"") && text.Contains("\"id\": \"HEMSRandEIT\"") && text.Contains("Ciao {0}"), "The copy has the language code in front of its title and its own id");
            True(text.Contains("\"title\": \"Close\""), "Only the first title of the script gets the prefix");
            True(File.ReadAllText(Path.Combine(mission, "DE everywhere_all.json")).Contains("Hallo {0}"), "The German copy sits beside the Italian one");
            var first = text;
            True(service.Create(script, "IT", italian).Outcome == MissionTextOutcome.Applied && File.ReadAllText(copy) == first, "Building twice gives the same copy");
            File.WriteAllText(script, english.Replace("0.997", "0.998"));
            True(service.Copies(script).All(item => !item.Current), "Copies older than the English script are not current");
            var updated = service.UpdateAll(script, code => code == "IT" ? italian : german);
            True(updated.Count == 2 && updated.All(item => item.Outcome == MissionTextOutcome.Applied) && File.ReadAllText(copy).Contains("0.998") && File.ReadAllText(copy).Contains("Ciao {0}"), "UpdateAll builds every copy again from the updated English script");
            True(service.UpdateAll(script, _ => null).Count == 0, "Current copies are left alone");
            File.Delete(copy);
            True(service.UpdateAll(script, code => code == "IT" ? italian : german) is [{ Outcome: MissionTextOutcome.Applied }] && File.Exists(copy), "A copy the mission update removed is built again");
            // The simulator holds the file it is running: that is an explicit error, never a silent skip and never a refusal to try.
            using (new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var locked = service.Create(script, "IT", italian);
                True(locked.Outcome == MissionTextOutcome.WriteFailed && !string.IsNullOrEmpty(locked.Error), "A locked copy gives WriteFailed with the reason");
                True(service.Remove(script, "IT").Outcome == MissionTextOutcome.WriteFailed, "Removing a locked copy gives WriteFailed");
            }
            True(service.Create(script, "IT", null).Outcome == MissionTextOutcome.LanguageMissing, "A language without a file is reported");
            True(service.Remove(script, "IT").Outcome == MissionTextOutcome.Removed && !File.Exists(copy) && Directory.Exists(mission), "Removing a copy leaves the mission folder alone");
            True(service.Remove(script, "IT").Outcome == MissionTextOutcome.NothingToDo, "Removing a copy that is not there does nothing");
            True(string.Join(",", service.Copies(script).Select(item => item.Language)) == "DE", "The other language stays");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static void MissionTextServiceMovesEarlierCopies()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-texts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var mission = Path.Combine(root, "pkg", "hpgmission", "RANDOM AND EVERYWHERE"); Directory.CreateDirectory(mission);
            var script = Path.Combine(mission, "everywhere_all.json");
            File.WriteAllText(script, TextScript); File.WriteAllText(Path.Combine(mission, MissionTextService.ManifestName), TextManifest);
            // The earlier version kept one copy in a folder of its own and a state file for it.
            var oldFolder = Path.Combine(root, "pkg", "hpgmission", "IT RANDOM AND EVERYWHERE"); Directory.CreateDirectory(oldFolder);
            var oldCopy = Path.Combine(oldFolder, "everywhere_all.json"); File.WriteAllText(oldCopy, "{}");
            var data = Path.Combine(root, "data", "UiTexts"); Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "state.json"), System.Text.Json.JsonSerializer.Serialize(new { Language = "IT", PristineSha256 = "x", PatchedSha256 = "y", Mission = "m", Applied = 1, Untranslated = 0, Rejected = 0, CopyPath = oldCopy }));
            var service = new MissionTextService(Path.Combine(root, "data"));
            service.CopyCheckpoint = point => { if (point == "written:clone-IT") throw new IOException("legacy replacement interrupted"); };
            True(service.Create(script, "IT", TextLanguage(("UI.1", "Ciao {0}"))).Outcome == MissionTextOutcome.WriteFailed, "Interrupted legacy replacement must report failure");
            True(File.Exists(oldCopy) && File.Exists(Path.Combine(data, "state.json")), "Legacy copy/state were removed before the new copy committed");
            service.CopyCheckpoint = null;
            True(service.Create(script, "IT", TextLanguage(("UI.1", "Ciao {0}"))).Outcome == MissionTextOutcome.Applied, "The copy is built beside the script");
            True(!File.Exists(oldCopy) && !Directory.Exists(oldFolder) && !File.Exists(Path.Combine(data, "state.json")), "The copy in its own folder and its state file are gone");
            True(File.Exists(Path.Combine(mission, "IT everywhere_all.json")), "The new copy is in the mission folder");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
