using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HPGMissionCompanion;

internal static class MissionSpeechBridgeTests
{
    sealed class Input : ISpeechInput
    {
        public event Action<string, float> Recognized;
        public event Action<string> Failed { add { } remove { } }
        public void Start(CultureInfo culture, string[] phrases) { }
        public void Dispose() { }
        public void Say() { Recognized?.Invoke("fixture request", 0.99f); }
    }
    sealed class Transport : IMissionSpeechTransport
    {
        public long Now;
        public bool Connected = true;
        public long Age;
        public readonly Dictionary<string, double> Values = new Dictionary<string, double>();
        public readonly List<MissionSpeechWrite[]> Requests = new List<MissionSpeechWrite[]>();
        public MissionSpeechSnapshot Read() { return new MissionSpeechSnapshot { Connected = Connected, ReceivedAt = Now - Age, Values = new Dictionary<string, double>(Values) }; }
        public void Publish(IReadOnlyList<MissionSpeechWrite> request)
        {
            Requests.Add(request.ToArray());
            foreach (var write in request) Values[write.Variable] = write.Value;
        }
    }
    static MissionSpeechContract Contract()
    {
        return new MissionSpeechContract { Schema = 1, ContractCode = 42, Culture = "en-US",
            ContractVar = "L:TEST_PROTOCOL", SessionVar = "L:TEST_SESSION", ReadyVar = "L:TEST_READY",
            RequestSessionVar = "L:TEST_REQ_SESSION", RequestCommandVar = "L:TEST_REQ_COMMAND", RequestSequenceVar = "L:TEST_REQ_SEQ",
            AckSequenceVar = "L:TEST_ACK_SEQ", AckResultVar = "L:TEST_ACK_RESULT",
            Actions = new[] { new MissionSpeechAction { Id = "fixture.request", Code = 7, AvailableVar = "L:TEST_AVAILABLE", Phrases = new[] { "fixture request" } } } };
    }
    // Heartbeat on the ready flag (user rule 2026-11-18): switched off, crashed (flag frozen) and alive missions.
    static void Configure(MissionSpeechBridge b, Transport t) { var speech = new SpeechCommands(() => new Input(), () => t.Now); b.ConfigureRecognition(speech); speech.Start(true); }
    static void RunHeartbeat(Action<bool, string> check)
    {
        Func<Transport> make = () =>
        {
            var d = Contract(); var t = new Transport();
            t.Values[d.ContractVar] = 42; t.Values[d.SessionVar] = 10; t.Values[d.ReadyVar] = 1; t.Values[d.RequestSequenceVar] = 0;
            t.Values[d.AckSequenceVar] = 0; t.Values[d.Actions[0].AvailableVar] = 1; return t;
        };
        var declaration = Contract();
        var tr = make();
        var bridge = new MissionSpeechBridge(declaration, tr, () => tr.Now, null); Configure(bridge, tr);
        bridge.BeatWriter = v => { tr.Values[declaration.ReadyVar] = v; return true; };
        check(bridge.Enable(), "Heartbeat: handshake accepted with ready 1");
        bridge.Poll(); check(tr.Values[declaration.ReadyVar] == 2 && bridge.IsReady, "Heartbeat: the program answers the flag with 2");
        for (int i = 1; i <= 6; i++) { tr.Now = i * 5000; tr.Values[declaration.ReadyVar] = 1; bridge.Poll(); }
        tr.Now += 14000; bridge.Poll(); check(bridge.IsReady, "Heartbeat: a mission refreshing the flag every 5 s stays ready");
        tr.Now += 2000; bridge.Poll(); check(!bridge.IsReady, "Heartbeat: a flag frozen at 2 for 15 s (crash) drops the bridge");
        tr.Now += 100; tr.Values[declaration.ReadyVar] = 2; check(!bridge.Enable() && !bridge.IsReady, "Heartbeat: a frozen 2 left by a dead mission cannot start a new handshake");
        tr.Values[declaration.ReadyVar] = 1; check(bridge.Enable(), "Heartbeat: a refreshed flag (1) starts a new handshake");
        // A bridge recreated by the program (recognizer switch) is ready at once while the last refresh is recent, and not when it is old.
        MissionSpeechBridge.ResetCarry();
        var t4 = make(); var b4 = new MissionSpeechBridge(declaration, t4, () => t4.Now, null); Configure(b4, t4); b4.BeatWriter = v => { t4.Values[declaration.ReadyVar] = v; return true; };
        b4.Enable(); b4.Poll(); t4.Now = 5000; t4.Values[declaration.ReadyVar] = 1; b4.Poll();
        var b5 = new MissionSpeechBridge(declaration, t4, () => t4.Now, null); Configure(b5, t4); t4.Now = 8000;
        check(t4.Values[declaration.ReadyVar] == 2 && b5.Enable() && b5.IsReady, "Heartbeat: a bridge recreated by the program accepts its own recent answer at once");
        var b6 = new MissionSpeechBridge(declaration, t4, () => t4.Now, null); Configure(b6, t4); t4.Now = 16000;
        check(!b6.Enable(), "Heartbeat: an answer older than 10 s (mission gone) is not accepted by a recreated bridge");
        MissionSpeechBridge.ResetCarry();
        var t2 = make(); var b2 = new MissionSpeechBridge(declaration, t2, () => t2.Now, null); Configure(b2, t2);
        b2.BeatWriter = v => { t2.Values[declaration.ReadyVar] = v; return true; };
        b2.Enable(); b2.Poll(); t2.Now = 1000; t2.Values[declaration.ReadyVar] = 0; b2.Poll();
        check(!b2.IsReady, "Heartbeat: ready 0 (mission switched off) drops the bridge at once");
        var t3 = make(); var b3 = new MissionSpeechBridge(declaration, t3, () => t3.Now, null); Configure(b3, t3);
        b3.BeatWriter = v => { t3.Values[declaration.ReadyVar] = v; return true; };
        b3.Enable(); b3.Poll(); t3.Now = 60000; b3.Poll();
        check(b3.IsReady, "Heartbeat: a mission that never refreshes the flag (older build) is never declared silent");
    }
    internal static void Run(Action<bool, string> check)
    {
        RunHeartbeat(check);
        var declaration = Contract(); var transport = new Transport();
        transport.Values[declaration.ContractVar] = 42; transport.Values[declaration.SessionVar] = 10;
        transport.Values[declaration.ReadyVar] = 1; transport.Values[declaration.RequestSequenceVar] = 0;
        transport.Values[declaration.AckSequenceVar] = 0; transport.Values[declaration.Actions[0].AvailableVar] = 1;
        var log = new List<string>();
        var bridge = new MissionSpeechBridge(declaration, transport, () => transport.Now, log.Add);
        var input = new Input();
        using (var speech = new SpeechCommands(() => input, () => transport.Now))
        {
            bridge.ConfigureRecognition(speech); speech.Start(true);
            speech.SetArmed(true); input.Say();
            check(!bridge.Submit(speech) && transport.Requests.Count == 0, "Bridge cannot send before explicit handshake");
            check(bridge.Enable(), "Bridge accepts a complete matching handshake");
            declaration.Actions[0].Code = 999;
            transport.Now = 2000; speech.SetArmed(true); input.Say();
            check(bridge.Submit(speech), "Declared phrase submits one action request");
            var writes = transport.Requests.Single();
            check(writes.Length == 3 && writes[0].Variable == declaration.RequestSessionVar && writes[0].Value == 10 &&
                writes[1].Value == 7 && writes[2].Variable == declaration.RequestSequenceVar && writes[2].Value == 1,
                "Bridge freezes contract, writes session/action first and commits sequence last");
            check(writes.All(write => write.Variable.StartsWith("L:TEST_REQ_", StringComparison.Ordinal)), "Bridge never writes mission state or availability variables");
            transport.Now = 4000; speech.SetArmed(true); input.Say();
            check(!bridge.Submit(speech) && transport.Requests.Count == 1, "Bridge allows only one request in flight");
            transport.Values[declaration.AckSequenceVar] = 1; transport.Values[declaration.AckResultVar] = 2;
            bridge.Poll(); check(bridge.Status == "Rejected by mission conditions", "Mission rejection is not reported as success");
            transport.Values[declaration.Actions[0].AvailableVar] = 0;
            transport.Now = 6000; speech.SetArmed(true); input.Say();
            check(!bridge.Submit(speech) && transport.Requests.Count == 1, "Hidden or disabled action cannot be submitted");
            transport.Values[declaration.Actions[0].AvailableVar] = 1; transport.Age = 501;
            transport.Now = 8000; speech.SetArmed(true); input.Say();
            check(!bridge.Submit(speech), "Stale mission telemetry blocks submission");
            transport.Age = 0; transport.Values[declaration.SessionVar] = 11;
            transport.Now = 10000; speech.SetArmed(true); input.Say();
            check(!bridge.Submit(speech), "Changed mission session blocks old recognition context");
            check(bridge.Enable(), "New session requires an explicit matching handshake");
            transport.Now = 12000; speech.SetArmed(true); input.Say(); bridge.Submit(speech);
            transport.Age = 501; transport.Now += 800; bridge.Poll();
            check(!bridge.IsReady && !bridge.Enable(), "A stale pending request is neither replayed nor discarded by a handshake");
            transport.Now += 1950; bridge.Poll();
            check(log.Contains("action=fixture.request session=11 sequence=2 outcome=sent elapsedMs=0") &&
                log.Contains("action=fixture.request session=11 sequence=2 outcome=timeout elapsedMs=2750"), "Log correlates the unanswered request with its measured wait");
            check(bridge.Status.Contains("timed out") && transport.Requests.Count == 2, "Missing acknowledgement times out without retry");
            check(bridge.OutcomeCode == "timeout" && bridge.OutcomeArg.Length > 0, "The timeout carries a code and the action for the localized status line (issue 156 C03)");
            // Issue 156: the missing answer does not block the next command; it goes out with a new sequence number.
            bridge.Poll();
            transport.Age = 0; bridge.Poll();
            check(bridge.IsReady && bridge.OutcomeCode == "timeout", "Fresh telemetry in the same session recovers without losing the timeout");
            transport.Now += 2000; speech.SetArmed(true); input.Say();
            check(bridge.Submit(speech) && transport.Requests.Count == 3 && transport.Requests[2][2].Value == 3, "A missing acknowledgement does not block the next command");
            // A late answer to the older sequence is not the result of the new command.
            transport.Values[declaration.AckSequenceVar] = 2; transport.Values[declaration.AckResultVar] = 1; bridge.Poll();
            check(bridge.Status != "Accepted by mission", "A late acknowledgement of an older sequence is not shown as the result of the new command");
            check(bridge.OutcomeCode == "sent-replaced" && bridge.AckSerial == 1, "Old acknowledgement did not change the current feedback");
            transport.Now += 80;
            transport.Values[declaration.AckSequenceVar] = 3; bridge.Poll();
            check(bridge.OutcomeCode == "done" && bridge.AckSerial == 2 &&
                log.Last() == "action=fixture.request session=11 sequence=3 outcome=done elapsedMs=80", "Matching acknowledgement clears the timeout and records the replacement sequence");
            bridge.Disable(); check(bridge.Status == "Disabled", "Bridge can be explicitly disabled without mission writes");
        }
        var invalid = Contract(); invalid.Actions[0].AvailableVar = invalid.RequestCommandVar;
        bool rejected = false; try { new MissionSpeechBridge(invalid, transport, () => 0); } catch (ArgumentException) { rejected = true; }
        check(rejected, "Command and condition LVARs cannot alias");
        invalid = Contract(); invalid.RequestCommandVar = "L:{local:ACTION}";
        rejected = false; try { new MissionSpeechBridge(invalid, transport, () => 0); } catch (ArgumentException) { rejected = true; }
        check(rejected, "Undeclared template LVAR expressions are rejected");
        transport.Connected = false;
        using (var speech = new SpeechCommands(() => new Input(), () => transport.Now))
        {
            var disconnected = new MissionSpeechBridge(Contract(), transport, () => transport.Now);
            disconnected.ConfigureRecognition(speech);
            check(!disconnected.Enable(), "Disconnected transport cannot enable bridge");
        }
        transport.Connected = true; transport.Values["L:TEST_SESSION"] = 12;
        transport.Values["L:TEST_ACK_SEQ"] = transport.Values["L:TEST_REQ_SEQ"];
        var freshInput = new Input();
        using (var speech = new SpeechCommands(() => freshInput, () => transport.Now))
        {
            var fresh = new MissionSpeechBridge(Contract(), transport, () => transport.Now);
            fresh.ConfigureRecognition(speech); speech.Start(true);
            speech.SetArmed(true); freshInput.Say();
            check(fresh.Enable() && !fresh.Submit(speech), "Handshake clears speech captured before activation");
            transport.Now += 2000; speech.SetArmed(true); freshInput.Say();
            check(fresh.Submit(speech), "Fresh session submits after explicit recovery");
            transport.Values["L:TEST_ACK_RESULT"] = 1;
            transport.Values["L:TEST_ACK_SEQ"] = transport.Values["L:TEST_REQ_SEQ"];
            fresh.Poll(); check(fresh.Status == "Accepted by mission", "Matching acknowledgement confirms acceptance, not operation completion");
        }
    }
}
