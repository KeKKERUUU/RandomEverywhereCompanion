using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace HPGMissionCompanion
{
    // The push-to-talk control: one keyboard key or one joystick button, read by polling so that it works while the simulator has the focus.
    // Nothing here records or stores keystrokes: only "is this one control down right now" is read, and only after the user enabled speech.
    internal sealed class SpeechPttBinding
    {
        // "none", "key" or "joy"
        public string Kind = "none";
        public int Vk;
        public int Device, Button;
        public string Name = "";
        internal bool IsSet { get { return Kind == "key" && Vk > 0 || Kind == "joy" && Device >= 0 && Button >= 0; } }
    }

    internal static class SpeechPttDevices
    {
        [StructLayout(LayoutKind.Sequential)]
        struct JOYINFOEX
        {
            public uint dwSize, dwFlags, dwXpos, dwYpos, dwZpos, dwRpos, dwUpos, dwVpos, dwButtons, dwButtonNumber, dwPOV, dwReserved1, dwReserved2;
        }
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("winmm.dll")] static extern int joyGetPosEx(int id, ref JOYINFOEX info);
        [DllImport("winmm.dll")] static extern int joyGetNumDevs();
        const uint JOY_RETURNBUTTONS = 0x80;
        const int MaxDevices = 16;

        internal static bool KeyDown(int vk) { return vk > 0 && vk < 256 && (GetAsyncKeyState(vk) & 0x8000) != 0; }

        // Pressed buttons of one joystick as a bit mask, 0 when the device is absent. Devices with more than 32 buttons expose the first 32 to WinMM.
        internal static uint JoystickButtons(int device)
        {
            if (device < 0 || device >= MaxDevices) return 0;
            var info = new JOYINFOEX { dwSize = (uint)Marshal.SizeOf(typeof(JOYINFOEX)), dwFlags = JOY_RETURNBUTTONS };
            return joyGetPosEx(device, ref info) == 0 ? info.dwButtons : 0;
        }

        internal static bool IsDown(SpeechPttBinding binding)
        {
            if (binding == null || !binding.IsSet) return false;
            return binding.Kind == "key" ? KeyDown(binding.Vk) : binding.Button < 32 && (JoystickButtons(binding.Device) & (1u << binding.Button)) != 0;
        }

        internal static string KeyName(int vk)
        {
            switch (vk)
            {
                case 0xA0: return "Left Shift";
                case 0xA1: return "Right Shift";
                case 0xA2: return "Left Ctrl";
                case 0xA3: return "Right Ctrl";
                case 0xA4: return "Left Alt";
                case 0xA5: return "Right Alt";
                default: return ((System.Windows.Forms.Keys)vk).ToString();
            }
        }

        internal static SpeechPttBinding FromKey(int vk) { return new SpeechPttBinding { Kind = "key", Vk = vk, Name = KeyName(vk) }; }
        internal static SpeechPttBinding FromJoystick(int device, int button) { return new SpeechPttBinding { Kind = "joy", Device = device, Button = button, Name = "Joystick " + (device + 1) + ", button " + (button + 1) }; }

        // Waits for the first key or joystick button pressed after the call (Escape cancels). Mouse buttons are never used.
        internal static SpeechPttBinding Learn(int seconds, Func<bool> cancelled = null)
        {
            var heldKeys = new HashSet<int>();
            for (int vk = 8; vk < 255; vk++) if (KeyDown(vk)) heldKeys.Add(vk);
            var heldJoy = new uint[MaxDevices];
            for (int d = 0; d < MaxDevices; d++) heldJoy[d] = JoystickButtons(d);
            var until = DateTime.UtcNow.AddSeconds(Math.Max(1, Math.Min(30, seconds)));
            while (DateTime.UtcNow < until && !(cancelled != null && cancelled()))
            {
                if (KeyDown(0x1B) && !heldKeys.Contains(0x1B)) return null;
                var fresh = new List<int>();
                for (int vk = 8; vk < 255; vk++) if (vk != 0x1B && !heldKeys.Contains(vk) && KeyDown(vk)) fresh.Add(vk);
                if (fresh.Count > 0)
                {
                    // Right and left modifiers also raise the generic Shift, Ctrl and Alt: prefer the side-specific one.
                    foreach (var vk in fresh) if (vk >= 0xA0 && vk <= 0xA5) return FromKey(vk);
                    foreach (var vk in fresh) if (vk != 0x10 && vk != 0x11 && vk != 0x12) return FromKey(vk);
                    return FromKey(fresh[0]);
                }
                for (int d = 0; d < MaxDevices; d++)
                {
                    uint now = JoystickButtons(d), added = now & ~heldJoy[d];
                    if (added != 0)
                    {
                        for (int b = 0; b < 32; b++) if ((added & (1u << b)) != 0) return FromJoystick(d, b);
                    }
                    heldJoy[d] = now;
                }
                Thread.Sleep(15);
            }
            return null;
        }
    }
}
