using System;
using System.IO;
using System.Linq;
using System.Text;
using HPGMissionCompanion;

// Issue 85: the embedded contract is the one of the mission repository; the app carries every action and speaks its confirmation.
internal static class MissionSpeechContractTests
{
    // Read-only commands: the mission answers them with its normal voice messages, no CMD.<code> confirmation (issue 85, point 4).
    static readonly int[] ReadOnlyCodes = { 129, 130, 131, 132, 133, 134, 135, 136, 138, 139, 140, 147, 149, 201 }; // noReadback in the mission (issue 155 C03)

    internal static void Run(Action<bool, string> check)
    {
        var text = SpeechController.EmbeddedContractText();
        foreach (var (language, culture) in new[] { ("EN", "en-US"), ("DE", "de-DE"), ("IT", "it-IT"), ("FR", "fr-FR") })
        {
            var contract = SpeechController.ParseContract(text, language, culture);
            check(contract.Actions.Length >= 33, language + ": the contract carries 33 or more actions, got " + contract.Actions.Length);
            check(contract.Actions.Select(a => a.Code).Distinct().Count() == contract.Actions.Length, language + ": action codes are distinct");
            check(contract.Actions.All(a => a.Phrases.Length > 0), language + ": every action has phrases");
            // Issue 147 C02 and 155 C01: the repeat briefing and the ten destination commands are in the contract with their code, variable and phrases.
            var expected = new (int Code, string Id)[] { (139, "repeat_briefing"), (140, "destination_menu"), (141, "destination_confirm"), (142, "destination_unload"), (143, "destination_unload_ambulance"),
                (144, "destination_unload_far_ambulance"), (145, "destination_pickup_doctor"), (146, "destination_drop_organ"), (147, "destination_cancel"), (148, "destination_cambu_yes"), (149, "destination_cambu_no"), (201, "hoist_power") };
            foreach (var (code, id) in expected)
            {
                var action = contract.Actions.FirstOrDefault(a => a.Code == code);
                check(action != null && action.Id == id && action.AvailableVar == "L:HMC_SPEECH_OK_" + id.ToUpperInvariant() && action.Phrases.Length > 0,
                    language + ": command " + code + " (" + id + ") is in the contract with its variable and phrases");
            }
            // The bridge validates names, codes and grammar; an invalid contract throws here.
            var bridge = new MissionSpeechBridge(contract, null_transport(), () => 0);
            check(bridge.ActionIds.Count() == contract.Actions.Length, language + ": the bridge accepts every action");
        }

        // V02: fields and actions the app does not know are ignored, never an error.
        var extended = text.Replace("\"actions\"", "\"futureField\": {\"a\": 1}, \"actions\"");
        extended = extended.Insert(extended.IndexOf("\"availableVar\"", StringComparison.Ordinal), "\"futureAction\": [1, 2], ");
        var tolerant = SpeechController.ParseContract(extended, "EN", "en-US");
        check(tolerant.Actions.Length == SpeechController.ParseContract(text, "EN", "en-US").Actions.Length, "Unknown fields and action members are ignored");

        // V03: every confirmation CMD.<code> exists in the base pack, except the read-only commands.
        var root = Path.Combine(Path.GetTempPath(), "re-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "EN.xml");
            using (var stream = typeof(Say).Assembly.GetManifestResourceStream("VoicePacks.EN.xml"))
            using (var output = File.Create(path)) stream.CopyTo(output);
            var pack = VoicePacks.Load(path);
            var missing = SpeechController.ParseContract(text, "EN", "en-US").Actions
                .Where(a => !ReadOnlyCodes.Contains(a.Code) && !pack.Messages.ContainsKey("CMD." + a.Code)).Select(a => a.Code).ToArray();
            check(missing.Length == 0, "The base pack lacks CMD confirmations for codes " + string.Join(",", missing));
        }
        finally { Directory.Delete(root, true); }

        // V01 (optional): the embedded file equals the one of the mission repository.
        var repository = Environment.GetEnvironmentVariable("HEMS_MISSION_REPO");
        if (!string.IsNullOrEmpty(repository) && File.Exists(Path.Combine(repository, "docs", "architecture", "speech-contract.json")))
        {
            var published = File.ReadAllText(Path.Combine(repository, "docs", "architecture", "speech-contract.json"), new UTF8Encoding(false)).Replace("\r\n", "\n");
            check(published == text.Replace("\r\n", "\n"), "The embedded speech contract differs from the mission repository");
        }
    }

    internal sealed class NoTransport : IMissionSpeechTransport
    {
        public MissionSpeechSnapshot Read() { return new MissionSpeechSnapshot(); }
        public void Publish(System.Collections.Generic.IReadOnlyList<MissionSpeechWrite> request) { }
    }
    static IMissionSpeechTransport null_transport() { return new NoTransport(); }
}
