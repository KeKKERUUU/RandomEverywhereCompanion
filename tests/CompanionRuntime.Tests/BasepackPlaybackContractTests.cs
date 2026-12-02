using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

internal static class BasepackPlaybackContractTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var settings = Ctx.Settings; var audio = Ctx.AudioDir; var sounds = AppSounds.MissionSoundRoot;
        var logger = Ctx.Log; var player = Ctx.Player;
        var folder = Path.Combine(root, "basepack-effects");
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize();
            Ctx.AudioDir = Path.Combine(folder, "Audio", "audio"); Directory.CreateDirectory(Ctx.AudioDir);
            AppSounds.MissionSoundRoot = Path.Combine(folder, "Basepack", "Sound"); Directory.CreateDirectory(AppSounds.MissionSoundRoot);
            var errors = new List<string>(); Ctx.Log = text => { if (text.StartsWith("[WARN]") || text.StartsWith("[ERROR]")) errors.Add(text); };
            var played = 0;
            var p = new Player(() => 0, (plan, text) => { throw new InvalidOperationException("An effect became synthesized speech."); },
                (lane, bytes) => { check(lane == Lanes.Fx && bytes.Length > 44, "Basepack effects use the FX output lane"); played++; });
            Ctx.Player = p;
            var names = new[] { "AND.NEW.DISPATCH.wav", "AND.NEW.DISPATCH1.wav", "AND.NEW.DISPATCH2.wav", "AND.NEW.DISPATCH3.wav", "AND.NEW.DISPATCH4.wav",
                "AND.crash.cough1.wav", "AND.crash.cough2.wav", "AND.crash.gasp_f.wav", "AND.crash.groan1.wav", "AND.crash.groan2.wav", "AND.crash.ow.wav", "AND.crash.rattle.wav" };
            foreach (var name in names)
            {
                var path = Path.Combine(AppSounds.MissionSoundRoot, name); File.WriteAllBytes(path, Tone());
                var before = File.ReadAllBytes(path);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                try
                {
                    check(AppSounds.Locate(Path.Combine(Ctx.AudioDir, name)) == path, "Direct Basepack source: " + name);
                    p.PlayAudioFile(name, 30);
                    check(p.ProcessNext(Lanes.Fx), "Queued effect reaches actual player: " + name);
                    check(File.ReadAllBytes(path).SequenceEqual(before), "Reading an effect preserves its installed bytes: " + name);
                }
                finally { File.SetAttributes(path, FileAttributes.Normal); }
            }
            check(played == names.Length && errors.Count == 0, "Every dispatch and crash effect reaches fake output without missing-sound warnings");
            check(!Directory.EnumerateFileSystemEntries(Ctx.AudioDir).Any(), "Playback creates no audio duplicates or staging files");
            var sibling = Directory.CreateDirectory(Ctx.AudioDir + "-foreign").FullName;
            File.WriteAllText(Path.Combine(sibling, "crew.wav"), "recording");
            check(AppSounds.Locate(Path.Combine(sibling, "crew.wav")) == null, "A prefix-sharing sibling is not the synthetic audio root");
            File.WriteAllText(Path.Combine(AppSounds.MissionSoundRoot, "crew.wav"), "recording");
            check(AppSounds.Locate(Path.Combine(Ctx.AudioDir, "crew.wav")) == null, "Ordinary recorded clips are not imported as synthetic effects");
            check(!SimLink.Connected, "Basepack playback contract never connects to MSFS");
            p.CancelAll();
        }
        finally { Ctx.Settings = settings; Ctx.AudioDir = audio; AppSounds.MissionSoundRoot = sounds; Ctx.Log = logger; Ctx.Player = player; }
    }
    private static byte[] Tone()
    {
        using (var memory = new MemoryStream())
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + 1600);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(1600);
            for (var i = 0; i < 800; i++) writer.Write((short)(i % 2 == 0 ? 1000 : -1000));
            return memory.ToArray();
        }
    }
}
