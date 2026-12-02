using System;
using System.Collections.Generic;
using System.Linq;
using HPGMissionCompanion;

// Wind and rotor noise under the intercom and the crew radio (user rules of 2026-11-21).
internal static class AmbientNoiseTests
{
    static AmbientInputs Base()
    {
        return new AmbientInputs { RotorRpm = 95, Collective = 50, SpeedKnots = 0, Doors = 0, Seats = 0, OnGround = true };
    }

    static bool Near(double a, double b) { return Math.Abs(a - b) < 0.001; }

    static byte[] Tone(int ms)
    {
        int sr = 22050, n = sr * ms / 1000;
        var b = new byte[44 + n * 2];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(b, 0); BitConverter.GetBytes(36 + n * 2).CopyTo(b, 4);
        System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(b, 8); BitConverter.GetBytes(16).CopyTo(b, 16);
        BitConverter.GetBytes((short)1).CopyTo(b, 20); BitConverter.GetBytes((short)1).CopyTo(b, 22);
        BitConverter.GetBytes(sr).CopyTo(b, 24); BitConverter.GetBytes(sr * 2).CopyTo(b, 28);
        BitConverter.GetBytes((short)2).CopyTo(b, 32); BitConverter.GetBytes((short)16).CopyTo(b, 34);
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(b, 36); BitConverter.GetBytes(n * 2).CopyTo(b, 40);
        for (int i = 0; i < n; i++) BitConverter.GetBytes((short)(6000 * Math.Sin(2 * Math.PI * 440 * i / sr))).CopyTo(b, 44 + i * 2);
        return b;
    }

    static double Rms(byte[] wav)
    {
        double sum = 0; int n = (wav.Length - 44) / 2;
        for (int i = 0; i < n; i++) { double x = BitConverter.ToInt16(wav, 44 + i * 2); sum += x * x; }
        return n > 0 ? Math.Sqrt(sum / n) : 0;
    }

    static byte[] Silence(int ms)
    {
        var b = Tone(ms);
        Array.Clear(b, 44, b.Length - 44);
        return b;
    }

    // how much the level changes over time: the spread of the RMS of 100 ms windows divided by their mean (0 = perfectly steady)
    static double Variation(byte[] wav)
    {
        int sr = 22050, win = sr / 10, n = (wav.Length - 44) / 2, count = n / win;
        if (count < 4) return 0;
        var level = new double[count]; double mean = 0;
        for (int w = 0; w < count; w++)
        {
            double sum = 0;
            for (int i = 0; i < win; i++) { double x = BitConverter.ToInt16(wav, 44 + (w * win + i) * 2); sum += x * x; }
            level[w] = Math.Sqrt(sum / win); mean += level[w];
        }
        mean /= count;
        if (mean < 1e-9) return 0;
        double var = 0; for (int w = 0; w < count; w++) var += (level[w] - mean) * (level[w] - mean);
        return Math.Sqrt(var / count) / mean;
    }

    // the share of the energy of the sample-to-sample difference over the energy of the signal: low for a rumble, high for a hiss
    static double HighShare(byte[] wav)
    {
        int n = (wav.Length - 44) / 2; double e = 0, d = 0; double prev = 0;
        for (int i = 0; i < n; i++)
        {
            double x = BitConverter.ToInt16(wav, 44 + i * 2);
            e += x * x; d += (x - prev) * (x - prev); prev = x;
        }
        return e > 0 ? d / e : 0;
    }

    internal static void Run(Action<bool, string> require)
    {
        var settings = Ctx.Settings; var log = Ctx.Log; var packs = VoicePacks.Packs;
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.Log = _ => { };

            var a = Base();
            a.RotorRpm = 0; a.Doors = AmbientRules.DoorPaxR; a.Seats = AmbientRules.SeatPax2;
            require(Near(AmbientRules.Exposure(a, true), 0), "Ambient: rotor stopped means no wind noise");

            a = Base(); a.Collective = 10;
            require(Near(AmbientRules.Exposure(a, true), 0), "Ambient: every door closed means no noise aboard");

            a = Base(); a.Doors = AmbientRules.DoorPaxR; a.Seats = AmbientRules.SeatPax2; a.Collective = 10;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepLow), "Ambient: below 20% collective the weak fixed step, at the open door");
            a.Collective = 50;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid), "Ambient: middle collective step");
            a.Collective = 80;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepHigh), "Ambient: high collective step");
            a.Collective = 50; a.SpeedKnots = 50;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid * AmbientRules.FastFactor), "Ambient: above 40 kt the second speed step");
            a.SpeedKnots = 30;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid), "Ambient: below 40 kt the first speed step");

            a = Base(); a.Doors = AmbientRules.DoorPaxR; a.Seats = AmbientRules.SeatPax1;   // PAX1 sits at the left door, the open one is the right
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid * AmbientRules.OthersAboard), "Ambient: another seat aboard gets 30% of the door seat");
            a.Seats = AmbientRules.SeatPax1 | AmbientRules.SeatPax3;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid), "Ambient: the highest seat counts, PAX3 is at the right door");

            a = Base(); a.Doors = AmbientRules.DoorCockpitR; a.Seats = AmbientRules.SeatPilot;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid), "Ambient: the pilot sits at the front right door");
            a.Seats = AmbientRules.SeatCopilot;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid * AmbientRules.OthersAboard), "Ambient: the copilot is at the front left door, not the right one");
            a = Base(); a.Doors = AmbientRules.DoorCargoL; a.Seats = AmbientRules.SeatPax4;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid), "Ambient: PAX4 at the rear doors with the helicopter on the ground");
            a.OnGround = false;
            require(Near(AmbientRules.Exposure(a, true), AmbientRules.StepMid * AmbientRules.OthersAboard), "Ambient: PAX4 does not count at the rear doors in flight");

            // crew radio: the worse of the two ends; outside the first 15 m full, to 30 m the share of the others, beyond nothing
            a = Base(); a.Collective = 80; a.OutsideMeters = 10;
            require(Near(AmbientRules.Exposure(a, false), 1.0), "Ambient: crew outside within 15 m on the crew radio, doors closed");
            a.OutsideMeters = 20;
            require(Near(AmbientRules.Exposure(a, false), AmbientRules.OthersAboard), "Ambient: crew outside between 15 and 30 m");
            a.OutsideMeters = 40;
            require(Near(AmbientRules.Exposure(a, false), 0), "Ambient: crew outside beyond 30 m");
            a.OutsideMeters = 0; a.OutsideZone = 1;
            require(Near(AmbientRules.Exposure(a, false), 1.0), "Ambient: without metres the zone up to 5 m counts as near");
            a.OutsideZone = 4;
            require(Near(AmbientRules.Exposure(a, false), 0), "Ambient: without metres the far zone is nothing");
            a.OutsideMeters = 10;
            require(Near(AmbientRules.Exposure(a, true), 0), "Ambient: the intercom ignores the distance of the people outside");

            // the seat and door variables of the aircraft
            VoicePacks.Packs = new List<VoicePack> { new VoicePack { Name = "AMBIENT-TEST", Version = 1, Vcp = "TEST" } };
            Say.ResetSession(); Say.SetBridgePack("AMBIENT-TEST");
            Say.OnWatch(SimLink.CtxValid, 0, 1, true);
            var names = Say.WatchNames();
            foreach (var n in SimLink.AmbDoors) require(names.Contains(n), "Ambient: watches " + n);
            foreach (var n in SimLink.AmbSeats) require(names.Contains(n), "Ambient: watches " + n);
            require(names.Contains(SimLink.AmbCollective) && names.Contains(SimLink.AmbRotor) && names.Contains(SimLink.CtxDist) && names.Contains(SimLink.CtxSpeed), "Ambient: watches collective, rotor, crew distance and speed");
            Say.OnWatch(SimLink.AmbSeats[0], 0, 1, true);   // pilot 1 = occupied
            Say.OnWatch(SimLink.AmbSeats[1], 1, 0, true);   // copilot 0 = occupied
            Say.OnWatch(SimLink.AmbSeats[3], 0, 1, true);   // PAX2
            Say.OnWatch(SimLink.AmbDoors[3], 0, 1, true);   // DOOR_PAX_R
            Say.OnWatch(SimLink.AmbRotor, 0, 90, false); Say.OnWatch(SimLink.AmbCollective, 0, 35, false); Say.OnWatch(SimLink.CtxSpeed, 0, 45, false); Say.OnWatch(SimLink.CtxDist, 0, 12, false);
            var now = Say.AmbientNow();
            require(now.Seats == (AmbientRules.SeatPilot | AmbientRules.SeatCopilot | AmbientRules.SeatPax2), "Ambient: seat variables become seat bits, the copilot seat is occupied at 0");
            require(now.Doors == AmbientRules.DoorPaxR && now.RotorRpm == 90 && now.Collective == 35 && now.SpeedKnots == 45 && now.OutsideMeters == 12, "Ambient: doors, rotor, collective, speed and distance are kept");
            Say.OnWatch(SimLink.AmbSeats[1], 0, 1, false);  // the copilot leaves the seat
            Say.OnWatch(SimLink.AmbDoors[3], 1, 0, false);
            now = Say.AmbientNow();
            require((now.Seats & AmbientRules.SeatCopilot) == 0 && now.Doors == 0, "Ambient: an empty seat and a closed door clear their bits");
            Say.ResetSession();
            require(Say.AmbientNow().Seats == 0 && Say.AmbientNow().RotorRpm == 0, "Ambient: a new session starts without the previous flight");

            // the sound itself
            var rs = new RadioSettings { NoiseLevel = 0, RadioNoiseLevel = 0, Tail = false, Beep = "None", Quality = "Clean" };
            var quiet = AudioFx.Apply(Tone(1500), 100, 100, true, rs);
            rs.AmbientAmp = 1.0;
            var windy = AudioFx.Apply(Tone(1500), 100, 100, true, rs);
            require(Rms(windy) > Rms(quiet) * 1.05 || Rms(windy) > Rms(quiet) + 100, "Ambient: the wind is audible under the line (" + (int)Rms(quiet) + " to " + (int)Rms(windy) + ")");
            // the gusts are new at every line (user, 2026-11-21), so the level is compared on the mean of several lines, not on one
            double meanHalf = 0, meanFull = 0;
            for (int run = 0; run < 6; run++)
            {
                rs.AmbientAmp = 0.3; meanHalf += Rms(AudioFx.Apply(Tone(1500), 100, 100, true, rs));
                rs.AmbientAmp = 1.0; meanFull += Rms(AudioFx.Apply(Tone(1500), 100, 100, true, rs));
            }
            require(meanHalf < meanFull, "Ambient: lower exposure is quieter on average (" + (int)(meanHalf / 6) + " against " + (int)(meanFull / 6) + ")");

            // the CHARACTER of the sound (user report 2026-11-21: the wind had become a steady hiss like the radio noise). Render a silent line so only the
            // noise is left, then compare the wind with the radio hiss: the wind is irregular (gusts) and low, the hiss is steady and in a higher band.
            double windVar = double.MaxValue, windLow = 0; double hissVar = 0, hissLow = 1;
            for (int run = 0; run < 4; run++)   // the wind pattern is new at every line: the worst of four runs must still pass
            {
                var wr = new RadioSettings { NoiseLevel = 0, RadioNoiseLevel = 0, Tail = false, Beep = "None", Quality = "Clean", AmbientAmp = 0.7 };
                var wind = AudioFx.Apply(Silence(8000), 100, 100, true, wr);
                windVar = Math.Min(windVar, Variation(wind)); windLow = Math.Max(windLow, HighShare(wind));
            }
            var hr = new RadioSettings { NoiseLevel = 40, RadioNoiseLevel = 40, Tail = false, Beep = "None", Quality = "Clean", AmbientAmp = 0 };
            var hiss = AudioFx.Apply(Silence(8000), 100, 100, true, hr);
            hissVar = Variation(hiss); hissLow = HighShare(hiss);
            require(Rms(hiss) > 100, "Ambient character: the reference radio hiss is audible (" + (int)Rms(hiss) + ")");
            require(windVar > 0.25, "Ambient character: the wind gusts, its level changes over time (variation " + windVar.ToString("0.00") + ", measured 0.34 or more for the wind and 0.03 for the hiss)");
            require(hissVar < 0.10, "Ambient character: the radio hiss stays steady (variation " + hissVar.ToString("0.00") + ")");
            require(windVar > hissVar * 2, "Ambient character: the wind is much more irregular than the hiss (" + windVar.ToString("0.00") + " against " + hissVar.ToString("0.00") + ")");
            require(windLow < hissLow * 0.5, "Ambient character: the wind has less than half the high frequency of the radio hiss (" + windLow.ToString("0.00") + " against " + hissLow.ToString("0.00") + ")");

            // the test button "Intercom + wind": the tag <ics:wind> is an intercom line that forces the wind, the plain tags never do
            var tw = TagParser.Parse("<actor1><ics:wind>Ready for the mission.", null).Single();
            require(tw.Radio == 1 && tw.Fx == "ics" && tw.Wind, "Ambient test button: <ics:wind> is an intercom line with the wind forced");
            var ti = TagParser.Parse("<actor1><ics>Ready for the mission.", null).Single();
            require(ti.Radio == 1 && ti.Fx == "ics" && !ti.Wind, "Ambient test button: the plain <ics> never forces the wind");
            require(!TagParser.Parse("<actor1><radio>Ready.", null).Single().Wind && !TagParser.Parse("<actor1><radio:off>Ready.", null).Single().Wind, "Ambient test button: radio and clean voice never force the wind");

            var r = new RadioSettings { AmbientLevel = 400 }; r.Normalize();
            require(r.AmbientLevel == 100 && new RadioSettings().AmbientOn && new RadioSettings().AmbientLevel == 25, "Ambient: level clamps to 100, defaults on at 25");
        }
        finally { Ctx.Settings = settings; Ctx.Log = log; VoicePacks.Packs = packs; Say.ResetSession(); }
    }
}
