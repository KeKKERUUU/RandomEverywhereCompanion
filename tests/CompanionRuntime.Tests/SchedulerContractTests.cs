using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

internal static class SchedulerContractTests
{
    internal static void Run(string root, Action<bool, string> require)
    {
        var packs = VoicePacks.Packs;
        try
        {
            VoicePacks.Packs = new List<VoicePack>();
            var report = Path.Combine(root, "scheduler-self-test.txt");
            require(QueueSelfTest.Run(report, null, null, false) == 0, "Existing production scheduler self-test is executed by the runtime harness");
            foreach (var line in File.ReadAllLines(report).Where(line => line.StartsWith("PASS ") || line.StartsWith("FAIL ")))
                require(line.StartsWith("PASS "), "Queue self-test: " + line.Substring(5));

            var failures = new List<string>();
            Action<bool, string> check = (ok, name) => { if (ok) require(true, name); else failures.Add(name); };
            Bounds(check);
            PlayerPath(root, check);
            require(failures.Count == 0, "Scheduler contract failures: " + string.Join("; ", failures));
        }
        finally { VoicePacks.Packs = packs; }
    }

    static SchedItem Item(int lane, int priority, string key = "")
    {
        return new SchedItem { Lane = lane, Prio = priority, Actor = lane + 1, Key = key };
    }

    static void Bounds(Action<bool, string> check)
    {
        // A fixed ceiling applies even when keys differ (or plain text has no key).
        foreach (var priority in new[] { 0, 1, 2, 3 })
        foreach (var keyed in new[] { false, true })
        {
            var core = new SchedCore(); var dropped = new List<SchedDrop>();
            var bounded = true;
            for (var n = 0; n < 1000; n++)
            for (var lane = 0; lane < Lanes.Count; lane++)
            {
                dropped.Clear(); core.Add(Item(lane, priority, keyed ? lane + "." + n : ""), dropped);
                bounded &= core.Pending[lane].Count <= 64 && core.PendingCount() <= 256;
            }
            check(bounded, "All four lanes stay bounded during priority " + priority + (keyed ? " distinct-key" : " plain-text") + " floods");
            core.Clear(-1, dropped, "cancelled");
            check(core.PendingCount() == 0, "Cancel drains every priority/lane after overload: " + priority + "/" + keyed);
        }

        var queue = new SchedCore(); var drops = new List<SchedDrop>();
        for (var n = 0; n < 64; n++) queue.Add(Item(Lanes.Crew, 2, "operation." + n), drops);
        var critical = Item(Lanes.Crew, 3, "critical"); queue.Add(critical, drops);
        check(queue.Pending[Lanes.Crew].Count == 64 && drops.Count == 1 && drops[0].Item.Key == "operation.0" &&
            queue.Next(Lanes.Crew, 0, drops) == critical, "Overload admits critical speech, evicts oldest lowest priority, and dispatches critical first");
        queue = new SchedCore(); drops.Clear();
        for (var n = 0; n < 65; n++) queue.Add(Item(Lanes.Radio, 3, "critical." + n), drops);
        check(queue.Pending[Lanes.Radio].Count == 64 && drops.Count == 1 && drops[0].Item.Key == "critical.0" &&
            queue.Pending[Lanes.Radio].Last().Key == "critical.64", "All-critical saturation retains the newest 64 pending calls deterministically");
        drops.Clear(); var lower = Item(Lanes.Radio, 2, "operation"); queue.Add(lower, drops);
        check(queue.Pending[Lanes.Radio].Count == 64 && drops.Count == 1 && drops[0].Item == lower,
            "Lower priority cannot displace a critical call in a full lane");

        queue = new SchedCore(); drops.Clear();
        for (var priority = 0; priority <= 3; priority++)
        for (var n = 0; n < 2; n++) queue.Add(Item(Lanes.Crew, priority, priority + "." + n), drops);
        var order = new List<string>(); SchedItem next;
        while ((next = queue.Next(Lanes.Crew, 0, drops)) != null) { order.Add(next.Key); queue.Finished(Lanes.Crew); }
        check(order.SequenceEqual(new[] { "3.0", "3.1", "2.0", "2.1", "1.0", "1.1", "0.0", "0.1" }),
            "All four priorities dispatch in order with FIFO within each priority");
        queue.Add(Item(Lanes.Crew, 2, "repeat"), drops); var replacement = Item(Lanes.Radio, 2, "repeat");
        queue.Add(replacement, drops);
        check(queue.PendingCount() == 1 && queue.Pending[Lanes.Radio][0] == replacement && drops.Count == 1,
            "Duplicate-key replacement spans lanes and leaves only the latest pending item");

        foreach (var age in new[] { 0, 5, 30 })
        {
            queue = new SchedCore(); drops.Clear(); var line = Item(Lanes.Crew, 2); line.Born = 10; line.MaxAge = age;
            queue.Add(line, drops);
            check(queue.Next(Lanes.Crew, 10 + age, drops) == line, "Expiry boundary is inclusive for age " + age);
            queue.Finished(Lanes.Crew); queue.Add(line, drops);
            check(age == 0 ? queue.Next(Lanes.Crew, 10000, drops) == line : queue.Next(Lanes.Crew, 10 + age + .001, drops) == null,
                "Zero effective age is unlimited; positive age expires only after the boundary: " + age);
        }
    }

    static void PlayerPath(string root, Action<bool, string> check)
    {
        var settings = Ctx.Settings; var voices = Ctx.Voices; var logger = Ctx.Log;
        var audio = Ctx.AudioDir; var player = Ctx.Player; var alert = Ctx.ActorAlert;
        var errors = new List<string>();
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.ActorAlert = null;
            Ctx.Voices = new List<VoiceInfo> { new VoiceInfo { Id = "test:voice", Display = "Fixture", Engine = "windows", Family = "en", Keys = new string[0] } };
            Ctx.Log = s => { if (s.StartsWith("[ERROR]")) errors.Add(s); };
            Ctx.AudioDir = root; Say.ResetSession();
            var wav = Silence(); File.WriteAllBytes(Path.Combine(root, "queue-fixture.wav"), wav);
            double now = 0; var heard = new List<string>(); var outputs = new List<int>(); var actors = new List<int>();
            Action<Plan, string> duringRender = null;
            var p = new Player(() => now, (plan, text) => { heard.Add(text); actors.Add(plan.Actor); if (duringRender != null) duringRender(plan, text); return wav; },
                (lane, bytes) => outputs.Add(lane));
            Ctx.Player = p;

            // Exercise the actual parser -> metadata -> Submit -> Next -> render/output path.
            foreach (var age in new[] { -1, 0, 5, 60 })
            foreach (var caller in new[] { 0, 30 })
            {
                var expected = age > 0 ? (caller > 0 ? Math.Min(age, caller) : age) : caller;
                var hint = new PackMessage { Key = "AGE", Actor = 2, Age = age };
                p.CancelAll(); heard.Clear(); now = 0;
                p.EnqueueText("<actor2>age", false, caller, hint);
                now = expected; p.ProcessNext(Lanes.Crew);
                check(heard.Count == 1, "Player preserves inclusive age boundary: message " + age + ", caller " + caller);
                heard.Clear(); now = 0; p.EnqueueText("<actor2>age", false, caller, hint);
                now = expected > 0 ? expected + .001 : 10000; p.ProcessNext(Lanes.Crew);
                check(heard.Count == (expected > 0 ? 0 : 1), "Player applies agreed caller/message expiry precedence: " + age + "/" + caller);
                outputs.Clear(); now = 0; p.PlayAudioFile("queue-fixture.wav", caller, hint);
                now = expected > 0 ? expected + .001 : 10000; p.ProcessNext(Lanes.Fx);
                check(outputs.Count == (expected > 0 ? 0 : 1), "Direct file path applies the same effective expiry: " + age + "/" + caller);
            }

            var packPath = Path.Combine(root, "queue-pack.xml");
            File.WriteAllText(packPath, "<voicepack name=\"QUEUE\" version=\"1\"><message key=\"META\" actor=\"2\" radio=\"off\" standin=\"1\" prio=\"3\" age=\"5\" topic=\"fixture\" rank=\"2\"><o>metadata</o></message>" +
                "<message key=\"WAV\" actor=\"2\" sfx=\"1\" wav=\"queue-fixture.wav\" age=\"0\"/></voicepack>");
            var pack = VoicePacks.Load(packPath); VoicePacks.Packs = new List<VoicePack> { pack }; Say.SetBridgePack(pack.Name);
            check(pack.Usable && pack.Messages["META"].StandIn && pack.Messages["META"].Prio == 3 && pack.Messages["META"].Age == 5 &&
                pack.Messages["META"].Topic == "fixture" && pack.Messages["META"].Rank == 2, "XML parser retains standin/prio/age/topic/rank");
            now = 0; heard.Clear(); p.EnqueueText("<actor2>superseded", false, 0, new PackMessage { Key = "OLD", Prio = 2, Topic = "fixture", Rank = 1 });
            p.EnqueueText("<say:META>", false, 30); p.ProcessNext(Lanes.Crew); p.ProcessNext(Lanes.Crew);
            check(heard.SequenceEqual(new[] { "metadata" }) && p.Idle(), "Pack topic/rank and priority propagate through expansion into the real player queue");
            heard.Clear(); now = 0; p.EnqueueText("<say:META>", false, 30); now = 5.001; p.ProcessNext(Lanes.Crew);
            check(heard.Count == 0 && p.Idle(), "Pack age survives expansion into real queue expiry");
            outputs.Clear(); now = 0; p.EnqueueText("<say:WAV>", false, 30); now = 30.001; p.ProcessNext(Lanes.Fx);
            check(outputs.Count == 0 && p.Idle(), "Sound-only say expansion retains the caller's expiry cap");
            now = 0; actors.Clear(); Say.OnWatch(SimLink.CtxMute, 0, 2, true);
            p.EnqueueText("<say:META>", false, 30); p.ProcessNext(Lanes.Crew);
            check(actors.SequenceEqual(new[] { 3 }), "Opted-in stand-in actor propagates from XML through expansion, queue and renderer");
            Say.OnWatch(SimLink.CtxMute, 2, 0, true);

            foreach (var mode in new[] { 0, 1, 2 })
            {
                p.CancelAll(); heard.Clear(); outputs.Clear(); now = 0; Ctx.Settings.OverlapMode = mode;
                bool crew = false, fx = false, critical = false;
                p.EnqueueText("<actor8><radio:ext>radio", false);
                p.EnqueueText("<actor2>crew", false);
                p.EnqueueFile(Path.Combine(root, "queue-fixture.wav"), false);
                duringRender = (plan, text) =>
                {
                    if (text != "radio") return;
                    crew = p.ProcessNext(Lanes.Crew); fx = p.ProcessNext(Lanes.Fx);
                    p.EnqueueText("<actor3>critical", false, 0, new PackMessage { Key = "URGENT", Prio = 3 });
                    critical = p.ProcessNext(Lanes.Crew);
                };
                // Mode 0 gives the priority-3 FX item first; drain it before starting the radio.
                if (mode == 0) p.ProcessNext(Lanes.Fx);
                p.ProcessNext(Lanes.Radio); duringRender = null;
                check(crew == (mode == 2) && critical == (mode != 0) && fx == (mode != 0),
                    "Production player enforces overlap mode " + mode + " across speech, critical calls and FX");
                p.CancelAll();
            }

            Ctx.Settings.OverlapMode = 2; heard.Clear(); outputs.Clear();
            bool sameActorPlayed = true;
            p.EnqueueText("<actor2><radio>first", false); p.EnqueueText("<actor2>second", false);
            duringRender = (plan, text) => { if (text == "first") sameActorPlayed = p.ProcessNext(Lanes.Crew); };
            p.ProcessNext(Lanes.Radio); duringRender = null; p.ProcessNext(Lanes.Crew);
            check(!sameActorPlayed && heard.SequenceEqual(new[] { "first", "second" }), "Actual player never speaks the same actor in two lanes simultaneously");

            outputs.Clear(); heard.Clear(); p.EnqueueText("<actor2>obsolete", false); p.EnqueueText("<actor2>pending", false);
            duringRender = (plan, text) =>
            {
                p.CancelAll(); Say.ResetSession(); duringRender = null;
                p.EnqueueText("<actor2>replacement session", false);
            };
            p.ProcessNext(Lanes.Crew);
            check(outputs.Count == 0, "Stopping/replacing a session during rendering suppresses stale output");
            p.ProcessNext(Lanes.Crew);
            check(outputs.Count == 1 && heard.SequenceEqual(new[] { "obsolete", "replacement session" }) && p.Idle(),
                "Session replacement drains old pending speech and keeps only new-session work");

            outputs.Clear(); heard.Clear(); bool injecting = false;
            p.EnqueueText("<actor2>small talk", false, 0, new PackMessage { Key = "SMALL", Prio = 0 });
            duringRender = (plan, text) => { if (injecting) return; injecting = true; p.EnqueueText("<actor3>urgent", false, 0, new PackMessage { Key = "URGENT", Prio = 3 }); };
            p.ProcessNext(Lanes.Crew); duringRender = null; p.ProcessNext(Lanes.Crew);
            check(outputs.Count == 1 && heard.SequenceEqual(new[] { "small talk", "urgent" }) && p.Idle(),
                "Critical arrival cancels in-flight low-priority rendering but delivers the critical replacement");
            check(errors.Count == 0, "Deterministic production player completed without swallowed errors: " + string.Join("; ", errors));
        }
        finally { Say.ResetSession(); Ctx.Settings = settings; Ctx.Voices = voices; Ctx.Log = logger; Ctx.AudioDir = audio; Ctx.Player = player; Ctx.ActorAlert = alert; }
    }

    static byte[] Silence()
    {
        using (var memory = new MemoryStream())
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + 1600);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(1600); writer.Write(new byte[1600]);
            return memory.ToArray();
        }
    }
}
