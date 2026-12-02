using System;
using System.Collections.Generic;
using System.Linq;
using HPGMissionCompanion;

internal static class PttFeedbackPreviewTests
{
    internal static void Run(Action<bool, string> require)
    {
        var previousSettings = Ctx.Settings;
        var previousSink = PttFeedback.Sink;
        var previousMaster = PttFeedback.Master;
        var played = new List<string>();
        try
        {
            Ctx.Settings = new Settings();
            var options = Ctx.Settings.Ptt;
            options.Enabled = true;
            options.Sidetone = false;
            options.Volume = 55;
            PttFeedback.Master = () => 40;
            PttFeedback.Sink = (file, level) => played.Add(file + "@" + level);

            var pressChoices = new[] { "None", "Click", "Beep1", "Beep2", "User" };
            var pressFiles = new[] { null, "click.wav", "beep1.wav", "beep2.wav", "user.wav" };
            for (var i = 0; i < pressChoices.Length; i++)
            {
                options.Press = pressChoices[i];
                played.Clear();
                PttFeedback.OnPress(true);
                var live = played.ToArray();
                var expected = pressFiles[i] == null ? new string[0] : new[] { pressFiles[i] + "@22" };
                require(live.SequenceEqual(expected), "PTT live press respects choice and master volume: " + pressChoices[i]);
                played.Clear();
                played.Clear(); PttFeedback.Preview("press");
                require(played.SequenceEqual(expected), "PTT press preview matches selected live sound: " + pressChoices[i]);
            }

            foreach (var choice in new[] { "None", "Squelch", "Beep" })
            foreach (var squelch in new[] { false, true })
            {
                options.Release = choice;
                options.Squelch = squelch;
                var file = choice == "Beep" ? "beep2.wav" : choice == "Squelch" && squelch ? "squelch.wav" : null;
                var expected = file == null ? new string[0] : new[] { file + "@22" };
                played.Clear();
                PttFeedback.OnRelease(true);
                require(played.SequenceEqual(expected), "PTT live release respects choice and squelch switch: " + choice + "/" + squelch);
                played.Clear();
                PttFeedback.Preview("release");
                require(played.SequenceEqual(expected), "PTT release preview matches selected live sound: " + choice + "/" + squelch);
            }

            options.Press = "Beep1";
            options.Release = "Beep";
            played.Clear();
            PttFeedback.OnPress(false);
            PttFeedback.OnRelease(false);
            require(played.SequenceEqual(new[] { "click.wav@22" }), "Without mission power only the click of the press sounds");
            played.Clear(); PttFeedback.Preview("press");
            PttFeedback.Preview("release");
            require(played.SequenceEqual(new[] { "beep1.wav@22", "beep2.wav@22" }), "PTT previews can audition selected sounds without mission power");

            played.Clear();
            options.Enabled = false;
            options.AckTones = false;
            options.NackTones = false;
            PttFeedback.OnPress(true);
            PttFeedback.OnRelease(true);
            require(played.Count == 0 && !PttFeedback.OnAcknowledgement(true, true) && !PttFeedback.OnAcknowledgement(false, true),
                "Disabled live PTT events remain silent");
            played.Clear(); PttFeedback.Preview("press");
            PttFeedback.Preview("release");
            PttFeedback.Preview("ack");
            PttFeedback.Preview("nack");
            require(played.SequenceEqual(new[] { "beep1.wav@22", "beep2.wav@22", "ack.wav@22", "nack.wav@22" }),
                "Explicit previews retain audition behavior for disabled live feedback");

            played.Clear();
            var rejected = false;
            try { PttFeedback.Preview("unknown"); }
            catch (ArgumentException) { rejected = true; }
            require(rejected && played.Count == 0, "Unknown PTT preview kind is rejected without playback");
        }
        finally
        {
            PttFeedback.Sink = previousSink;
            PttFeedback.Master = previousMaster;
            Ctx.Settings = previousSettings;
        }
    }
}
