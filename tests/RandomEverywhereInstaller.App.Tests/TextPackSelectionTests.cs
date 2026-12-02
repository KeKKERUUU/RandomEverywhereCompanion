using System.IO;
using System.Reflection;
using RandomEverywhereInstaller.Infrastructure.Updates;
using System.Text.Json;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void TextPackFallbackSelection()
    {
        using var fixture = new Fixture();
        var packs = new[] { Pack("DE", 9), Pack("EN", 16), Pack("FR", 1) };
        ApplyPackSnapshot(fixture.Vm, packs, selected: "", language: "EN");
        Check(fixture.Vm.TextPack?.Id == "EN", "An English user received alphabetical DE");
        ApplyPackSnapshot(fixture.Vm, packs, selected: "missing", language: "FR");
        Check(fixture.Vm.TextPack?.Id == "FR", "Missing saved selection ignored the configured language");
        ApplyPackSnapshot(fixture.Vm, packs, selected: "missing", language: "IT");
        Check(fixture.Vm.TextPack?.Id == "EN", "An unavailable language did not fall back to English");
        ApplyPackSnapshot(fixture.Vm, packs, selected: "fr", language: "EN");
        Check(fixture.Vm.TextPack?.Id == "FR", "An explicit usable selection was not matched case-insensitively");
        ApplyPackSnapshot(fixture.Vm, [Pack("DE", 9)], selected: "", language: "EN");
        Check(fixture.Vm.TextPack?.Id == "DE", "Last-resort usable selection was lost");
    }

    private static void TextPackRuntimeSelection()
    {
        using var fixture = new Fixture();
        ApplyPackSnapshot(fixture.Vm, [Pack("Broken", 0, false), Pack("DE", 9), Pack("EN", 16), Pack("FR", 1)],
            selected: "", language: "EN", effective: "FR");
        Check(fixture.Vm.TextPack?.Id == "FR", "The shell replaced the worker's mission-aware selection");
        Check(fixture.Vm.TextPacks.All(pack => pack.Id != "Broken"), "An unusable pack remained selectable");
        ApplyPackSnapshot(fixture.Vm, [Pack("Broken", 0, false)], selected: "Broken", language: "EN", effective: "");
        Check(fixture.Vm.TextPack is null && fixture.Vm.TextPacks.Count == 0, "An unusable-only library invented a usable selection");
        ApplyPackSnapshot(fixture.Vm, [new { Name = "Broken", Version = 0, Check = "Legacy fixture" }, new { Name = "EN", Version = 16, Check = "Legacy fixture" }],
            selected: "Broken", language: "EN");
        Check(fixture.Vm.TextPack?.Id == "EN" && fixture.Vm.TextPacks.Count == 1, "A legacy snapshot without Usable exposed an invalid pack");
    }

    private static void PackUpdateCommandsUseEnglish()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        var folder = Directory.CreateDirectory(Path.Combine(f.Vm.StoragePath, "voicepacks")).FullName;
        var stale = Directory.CreateDirectory(Path.Combine(f.Vm.DataStoragePath, "Audio", "voicepacks")).FullName;
        File.WriteAllText(Path.Combine(stale, "EN.xml"), "<voicepack name='EN' version='99'/>");
        var installed = new Dictionary<string, int> { ["EN"] = 41, ["FR"] = 25, ["DE"] = 27 };
        foreach (var (name, version) in installed)
            File.WriteAllText(Path.Combine(folder, name + ".xml"), $"<voicepack name='{name}' version='{version}'/>");
        File.WriteAllText(Path.Combine(folder, "00-future.xml"), "<voicepack name='EN' version='100' minapp='999.0'/>");
        var en = f.Vm.PackUpdates.Single(p => p.Name == "EN");
        var fr = f.Vm.PackUpdates.Single(p => p.Name == "FR");
        var de = f.Vm.PackUpdates.Single(p => p.Name == "DE");
        foreach (var (row, version) in new[] { (en, 43), (fr, 29), (de, 28) })
        {
            row.Published = version;
            row.Info = new PackUpdateInfo(row.Name, version, 43, "fixture", "", "", System.Text.Encoding.UTF8.GetBytes(row.Name), "");
        }
        RefreshNotes(f.Vm);
        var frRow = f.Vm.UpdateRows[f.Vm.PackUpdates.IndexOf(fr) + 2];
        var enRow = f.Vm.UpdateRows[f.Vm.PackUpdates.IndexOf(en) + 2];
        RunCommand(frRow.InstallCommand!);
        Check(dialogs.Confirmations == 1 && dialogs.Message.Contains("v41 → v43") && dialogs.Message.Contains("v25 → v29") &&
            !dialogs.Message.Contains("v27 → v28"), "Single translation confirmation did not contain exactly its prerequisite and requested update");
        enRow.Selected = false;
        RunCommand(f.Vm.UpdateAllCommand);
        Check(dialogs.Confirmations == 2 && dialogs.Message.Contains("v41 → v43", StringComparison.Ordinal) &&
            dialogs.Message.IndexOf("v41 → v43", StringComparison.Ordinal) < dialogs.Message.IndexOf("v27 → v28", StringComparison.Ordinal) &&
            dialogs.Message.Contains("v25 → v29"), "Combined confirmation did not show all updates once with English first");
        en.Info = null; en.Published = 0; en.CheckFailed = true;
        RefreshNotes(f.Vm);
        RunCommand(frRow.InstallCommand!);
        Check(dialogs.Confirmations == 2 && f.Vm.Status.Contains("EN 43") && f.Vm.Status.Contains("41"), "Missing English version was not explained before importing");
        RunCommand(f.Vm.InstallPackUpdatesCommand);
        Check(dialogs.Confirmations == 2 && f.Vm.Status.Contains("FR") && f.Vm.Status.Contains("DE") && f.Vm.Status.Contains("41"), "Pack-only command silently skipped its blocked updates");
        en.Info = new PackUpdateInfo("EN", 43, 0, "fixture", "", "", "EN"u8.ToArray(), "");
        foreach (var mode in new[] { "error", "stale", "success" })
        {
            var calls = new List<string>();
            var task = f.Vm.ImportPackUpdatesAsync([en, fr, de], file =>
            {
                var name = File.ReadAllText(file);
                calls.Add(name);
                if (mode == "error") throw new IOException("fixture import failed");
                if (mode == "success") installed[name] = name == "EN" ? 43 : name == "FR" ? 29 : 28;
                return Task.FromResult(PackSnapshot(installed.Select(pair => Pack(pair.Key, pair.Value)).ToArray()));
            });
            Exception? failure = null;
            try { AwaitWizardTask(task); }
            catch (Exception error) when (error is IOException or InvalidOperationException) { failure = error; }
            Check(mode == "success" ? failure is null && calls.SequenceEqual(["EN", "FR", "DE"]) :
                failure is not null && calls.SequenceEqual(["EN"]), "Unexpected dependent imports after " + mode);
            Check(!Directory.EnumerateFiles(Path.Combine(f.Vm.DataStoragePath, "Temp"), "HPGPack-*.xml").Any(), "Import kept a staged pack");
        }
    }

    private static void SelectedTranslationUpdatesThroughWorker()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs, savedCommunity: true);
        var folder = Directory.CreateDirectory(Path.Combine(f.Vm.StoragePath, "voicepacks")).FullName;
        // Versions above the bundled seed isolate an update from the worker's normal startup refresh.
        var originals = new Dictionary<string, string>();
        foreach (var (name, installed, target) in new[] { ("EN", 1041, 1043), ("FR", 1025, 1029), ("DE", 1027, 1028) })
        {
            originals[name] = $"<voicepack name='{name}' version='{installed}'/>";
            File.WriteAllText(Path.Combine(folder, name + ".xml"), originals[name]);
            var xml = $"<voicepack name='{name}' version='{target}'" + (name == "EN" ? "/>" : " basever='1043'/>");
            var row = f.Vm.PackUpdates.Single(p => p.Name == name);
            row.Info = new PackUpdateInfo(name, target, name == "EN" ? 0 : 1043, "fixture", "", "", System.Text.Encoding.UTF8.GetBytes(xml), "");
            row.Published = target;
        }
        RefreshNotes(f.Vm);
        f.Vm.UpdateRows[f.Vm.PackUpdates.IndexOf(f.Vm.PackUpdates.Single(row => row.Name == "EN")) + 2].Selected = false;
        var command = (RandomEverywhereInstaller.App.Infrastructure.AsyncRelayCommand)f.Vm.UpdateAllCommand;
        AwaitWizardTask(command.ExecuteAsync());
        Check(dialogs.Confirmations == 1 && originals.All(pair => File.ReadAllText(Path.Combine(folder, pair.Key + ".xml")) == pair.Value)
            && !Directory.Exists(Path.Combine(folder, "obsolete")), "Declining the combined plan touched installed packs");
        dialogs.Result = true;
        try
        {
            AwaitWizardTask(command.ExecuteAsync(), TimeSpan.FromSeconds(90));
            Check(dialogs.Confirmations == 2 && f.Vm.Status == f.Vm.L["C.Upd.Done"], "Worker-backed update failed: " + f.Vm.Status + " " + f.Vm.Detail);
            foreach (var pack in f.Vm.PackUpdates)
                Check(pack.Installed == pack.Published && !pack.HasUpdate, "Worker reply did not refresh " + pack.Name);
            var archives = Directory.GetFiles(Path.Combine(folder, "obsolete"), "*.xml").Select(File.ReadAllText).ToArray();
            Check(archives.Length == 3 && originals.Values.All(archives.Contains), "Worker did not archive every original");
        }
        finally
        {
            var release = typeof(CompanionViewModel).GetMethod("ReleaseRuntimeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            AwaitWizardTask((Task)release.Invoke(f.Vm, null)!, TimeSpan.FromSeconds(30));
        }
    }

    private static object Pack(string name, int version, bool usable = true) => new { Name = name, Version = version, Usable = usable, Check = "Fixture" };

    private static void ApplyPackSnapshot(CompanionViewModel vm, object[] packs, string selected, string language, string? effective = null, object[]? voices = null)
    {
        typeof(CompanionViewModel).GetMethod("ApplySnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [PackSnapshot(packs, selected, language, effective, voices), true]);
    }

    private static JsonElement PackSnapshot(object[] packs, string selected = "", string language = "EN", string? effective = null, object[]? voices = null)
    {
        var snapshot = new Dictionary<string, object?>
        {
            ["Running"] = false, ["SimConnected"] = false, ["SimStatus"] = "Fixture", ["Logs"] = Array.Empty<string>(),
            ["Devices"] = new[] { "" }, ["Voices"] = voices ?? Array.Empty<object>(), ["RecordedPacks"] = Array.Empty<object>(),
            ["TextPacks"] = packs, ["Actors"] = Array.Empty<string>(),
            ["Preferences"] = new { RecordedPack = "", RecordedDevice = "", RecordedVolume = 100, RecordedMasterMuted = false },
            ["Settings"] = new
            {
                BridgePack = selected, DefaultLanguage = language, MasterVolume = 100,
                AudioOut = new { HeadsetDevice = "", ExternalDevice = "", HeadsetLevel = 100, ExternalLevel = 100, NotifyLevel = 100 },
                Radio = new { Quality = "Clean", Beep = "None", NoiseLevel = 0, BeepLevel = 0, Tail = false },
                AutoAudioInhibit = true, UseMissionVolumes = true, Variety = "normal", CallSignMode = "livery", CallSign = "",
                Languages = new Dictionary<string, object>()
            }
        };
        if (effective is not null) snapshot["EffectiveTextPack"] = effective;
        return JsonSerializer.SerializeToElement(snapshot);
    }
}
