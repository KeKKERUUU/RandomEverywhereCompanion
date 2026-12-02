// HPG Mission Companion - wind and rotor noise under the intercom and the crew radio (the user's rules of 2026-11-21); every number is here and nowhere else.
using System;

namespace HPGMissionCompanion
{
    // How loud the wind of the rotor is on a line of the intercom (ICS) or of the crew radio (polycon). The external radio (dispatcher, hospital) never gets it.
    // The position of the speaker comes from the seats of the cabin (their ON/OFF variables), never from the actors: the people move between seats.
    internal static class AmbientRules
    {
        public const double RotorTurningAbove = 30;     // L:H145_SDK_ROTOR_RPM: the rotor is turning above this value (my choice)
        public const double CollectiveLow = 20;         // L:Collective is 0-100: below this the downwash is weak
        public const double CollectiveMid = 60;         // 2 steps above the first one (my choice, to be adjusted)
        public const double StepLow = 0.35, StepMid = 0.7, StepHigh = 1.0;
        public const double FastKnots = 40;             // above this ground speed the relative wind is stronger
        public const double FastFactor = 1.3;
        public const double OthersAboard = 0.3;         // an open door raises the noise of everybody aboard: 30% of the one at the door
        public const double OutsideNear = 15;           // m: outside the helicopter the full level up to here
        public const double OutsideFar = 30;            // m: from here on nothing; between the two the level of the others aboard
        public const int ZoneNearM = 5, ZoneMidM = 25, ZoneFarM = 99; // distance used when the mission publishes zones only (HMC_ZONE_CREW 1, 2, other)

        // bits of AmbientInputs.Doors
        public const int DoorCockpitL = 1, DoorCockpitR = 2, DoorPaxL = 4, DoorPaxR = 8, DoorCargoL = 16, DoorCargoR = 32;
        // bits of AmbientInputs.Seats
        public const int SeatPilot = 1, SeatCopilot = 2, SeatPax1 = 4, SeatPax2 = 8, SeatPax3 = 16, SeatPax4 = 32;

        public static double Air(AmbientInputs a)
        {
            if (a.RotorRpm < RotorTurningAbove) return 0;
            double step = a.Collective < CollectiveLow ? StepLow : a.Collective < CollectiveMid ? StepMid : StepHigh;
            return a.SpeedKnots >= FastKnots ? Math.Min(1.0, step * FastFactor) : step;
        }

        // the door next to every seat (user, 2026-11-21): pilot front right, copilot front left, PAX1 cabin left, PAX2 and PAX3 cabin right,
        // PAX4 (helicopter on the ground, patient loading) the rear doors
        public static int DoorsOfSeat(int seat, bool onGround)
        {
            switch (seat)
            {
                case SeatPilot: return DoorCockpitR;
                case SeatCopilot: return DoorCockpitL;
                case SeatPax1: return DoorPaxL;
                case SeatPax2: case SeatPax3: return DoorPaxR;
                case SeatPax4: return onGround ? DoorCargoL | DoorCargoR : 0;
                default: return 0;
            }
        }

        // 1 at an open door, OthersAboard anywhere else aboard while any door is open, 0 with every door closed
        public static double Aboard(AmbientInputs a)
        {
            if (a.Doors == 0) return 0;
            for (int seat = 1; seat <= SeatPax4; seat <<= 1)
                if ((a.Seats & seat) != 0 && (DoorsOfSeat(seat, a.OnGround) & a.Doors) != 0) return 1.0;
            return OthersAboard;
        }

        public static double Outside(AmbientInputs a)
        {
            double d = a.OutsideMeters;
            if (d <= 0)
            {
                if (a.OutsideZone <= 0) return 0;                  // nobody outside, or not published
                d = a.OutsideZone == 1 ? ZoneNearM : a.OutsideZone == 2 ? ZoneMidM : ZoneFarM;
            }
            return d <= OutsideNear ? 1.0 : d <= OutsideFar ? OthersAboard : 0;
        }

        // the exposure of a line, 0-1 (before the level the user chose). Intercom: the cabin. Crew radio (polycon): the worse of the two ends.
        public static double Exposure(AmbientInputs a, bool intercom)
        {
            double air = Air(a);
            if (air <= 0) return 0;
            double w = Aboard(a);
            if (!intercom) w = Math.Max(w, Outside(a));
            return Math.Max(0, Math.Min(1.0, air * w));
        }
    }

    internal struct AmbientInputs
    {
        public double RotorRpm;        // L:H145_SDK_ROTOR_RPM
        public double Collective;      // L:Collective, 0-100
        public double SpeedKnots;      // L:HMC_GS_KT (the mission, 5 kt steps)
        public int Doors;              // AmbientRules.Door* bits that are open
        public int Seats;              // AmbientRules.Seat* bits that are occupied
        public bool OnGround;          // not L:HMC_AIRBORNE
        public double OutsideMeters;   // L:HMC_CREW_DIST: the nearest crew member outside, 0 = nobody or not published
        public int OutsideZone;        // L:HMC_ZONE_CREW (0 unknown, 1 up to 5 m, 2 up to 30 m, 3 up to 100 m, 4 beyond): used when OutsideMeters is 0
    }
}
