using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using HPGMissionCompanion;

internal static class WorldRevisionContractTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        const string revision = "L:HMC_DATA_REV";
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var workerType = typeof(Worker);
        var simType = typeof(SimLink);
        check(simType.GetField("worker", flags).GetValue(null) == null && Ctx.Player == null &&
            typeof(RecordedAudio).GetField("player", flags).GetValue(null) == null,
            "Revision fixture starts without simulator or audio workers");
        var savedWorker = new[] { "preferences", "running", "server" }.ToDictionary(name => name, name => workerType.GetField(name, flags).GetValue(null));
        var savedSim = new[] { "stop", "connected", "outDirty", "watch", "watchVersion" }.ToDictionary(name => name, name => simType.GetField(name, flags).GetValue(null));
        var outputs = (Dictionary<string, double>)simType.GetField("outputs", flags).GetValue(null);
        var savedOutputs = new Dictionary<string, double>(outputs);
        var watch = SimLink.OnWatch; var atc = SimLink.OnAtcStrings;
        var settings = Ctx.Settings; var baseDir = Ctx.BaseDir; var voices = Ctx.Voices; var log = Ctx.Log;
        var packs = VoicePacks.Packs;
        var selected = RecordedAudio.Selected; var device = RecordedAudio.Device;
        var volume = RecordedAudio.Volume; var muted = RecordedAudio.MasterMuted; var mutedNames = RecordedAudio.Muted.ToArray();
        var alertLevel = NewDispatchAlerts.Level;
        var json = new JavaScriptSerializer();
        var dispatch = workerType.GetMethod("Dispatch", flags);
        try
        {
            outputs.Clear();
            Ctx.BaseDir = Directory.CreateDirectory(Path.Combine(root, "world-revision-command")).FullName;
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.Settings.Names = "functions";
            Ctx.Voices = new List<VoiceInfo>(); VoicePacks.Packs = new List<VoicePack>();
            Ctx.Log = delegate { };
            workerType.GetField("preferences", flags).SetValue(null, new RuntimePreferences());
            workerType.GetField("running", flags).SetValue(null, false);
            workerType.GetField("server", flags).SetValue(null, null);
            foreach (var mode in new[] { "recorded", "synthetic" })
            {
                // Use the actual IPC serializer and configure dispatcher, not a
                // second implementation of its number/publication behavior.
                var payload = (Dictionary<string, object>)json.DeserializeObject(
                    "{\"Mode\":\"" + mode + "\",\"WorldDataRevision\":17}");
                var snapshot = (Dictionary<string, object>)json.DeserializeObject(json.Serialize(
                    dispatch.Invoke(null, new object[] { "configure", payload })));
                check(outputs[revision] == 17 && (string)snapshot["Mode"] == mode,
                    mode + " configure IPC publishes the exact shared-data revision");
                check(!(bool)snapshot["Running"] && !(bool)snapshot["SimConnected"] && simType.GetField("worker", flags).GetValue(null) == null,
                    mode + " revision configuration never opens SimConnect");

                var written = new List<double>();
                var defined = new List<string>();
                var ids = SimLink.DefineOutputs((id, name) => { defined.Add(name); return true; });
                Func<uint, double, string, bool> write = (id, value, name) => { if (name == revision) written.Add(value); return true; };
                check(defined.Count(name => name == revision) == 1 && ids.Values.Distinct().Count() == ids.Count,
                    "Every connection defines the revision exactly once with a unique data ID");
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 17d }), "Initial connection flushes the configured revision");
                written.Clear();
                SimLink.Publish(revision, 17);
                check(SimLink.FlushOutputs(ids, write) && written.Count == 0, "An unchanged revision creates no duplicate write");
                SimLink.Publish(revision, 18);
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 18d }), "Changed revision is published without reconnecting");
                written.Clear(); SimLink.RefreshOutputs();
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 18d }), "Ping republishes the revision after a simulator-side reset");
                written.Clear(); SimLink.RefreshOutputs();
                check(!SimLink.FlushOutputs(ids, (id, value, name) => name != revision), "A failed revision write reports connection failure");
                ids = SimLink.DefineOutputs((id, name) => true);
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 18d }), "Reconnect republishes a revision whose write failed");
                written.Clear(); SimLink.RefreshOutputs();
                SimLink.FlushOutputs(ids, (id, value, name) => { if (name == revision) SimLink.Publish(revision, 19); return true; });
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 19d }), "Publication during a flush remains dirty for the next flush");
                SimLink.Stop(); written.Clear();
                ids = SimLink.DefineOutputs((id, name) => true);
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 19d }), "Stop/reconnect retains the newest revision independently of audio mode");
                written.Clear();
                var rejectedDefinition = SimLink.DefineOutputs((id, name) => name != revision);
                check(SimLink.FlushOutputs(rejectedDefinition, write) && written.Count == 0 && outputs[revision] == 19,
                    "Rejected native definition retains the desired revision for a later connection");
                ids = SimLink.DefineOutputs((id, name) => true);
                check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 19d }),
                    "Reconnect recovers a previously rejected revision definition");
            }
            foreach (var value in new[] { -1, 0, int.MaxValue })
            {
                var payload = (Dictionary<string, object>)json.DeserializeObject(json.Serialize(new { Mode = "recorded", WorldDataRevision = value }));
                dispatch.Invoke(null, new object[] { "configure", payload });
                check(outputs[revision] == Math.Max(0, value), "Revision IPC preserves integer bounds/clamps negative " + value);
            }
            dispatch.Invoke(null, new object[] { "configure", new Dictionary<string, object> { { "Mode", "recorded" } } });
            check(outputs[revision] == 0, "Older configuration payload without a revision resets it to zero, not stale state");
            check(simType.GetField("worker", flags).GetValue(null) == null &&
                typeof(RecordedAudio).GetField("player", flags).GetValue(null) == null && Ctx.Player == null,
                "Revision IPC and reconnect tests never created simulator or playback workers");
        }
        finally
        {
            Say.ResetSession();
            foreach (var pair in savedWorker) workerType.GetField(pair.Key, flags).SetValue(null, pair.Value);
            foreach (var pair in savedSim) simType.GetField(pair.Key, flags).SetValue(null, pair.Value);
            outputs.Clear(); foreach (var pair in savedOutputs) outputs.Add(pair.Key, pair.Value);
            SimLink.OnWatch = watch; SimLink.OnAtcStrings = atc;
            Ctx.Settings = settings; Ctx.BaseDir = baseDir; Ctx.Voices = voices; Ctx.Log = log; VoicePacks.Packs = packs;
            RecordedAudio.Selected = selected; RecordedAudio.Device = device; RecordedAudio.SetVolume(volume); RecordedAudio.SetMuted(muted);
            RecordedAudio.Muted.Clear(); foreach (var name in mutedNames) RecordedAudio.Muted.Add(name);
            NewDispatchAlerts.Level = alertLevel;
        }
    }
}
