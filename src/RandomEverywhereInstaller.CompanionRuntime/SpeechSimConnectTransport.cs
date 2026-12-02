using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace HPGMissionCompanion
{
    // Independent opt-in connection: it never shares the audio session link, so speech commands cannot disturb the voices
    // and the voices cannot replay a command. The mission owns every variable it reads; the only variables written are the
    // three request fields of the contract, in order, with the sequence last.
    internal sealed class SpeechSimConnectTransport : IMissionSpeechTransport, IDisposable
    {
        // The language of the voice commands, published by the program for the mission (0 English, 1 Italian, 2 German, 3 French, 4 Spanish). Not part of the request handshake:
        // a mission that does not read it, or a program that does not write it, leaves 0 and the mission stays in English.
        internal const string LanguageVar = "L:HMC_SPEECH_LANG";
        readonly string[] reads, writes;
        readonly string readyVar;
        readonly Func<long> clock;
        IntPtr handle;
        MissionSpeechSnapshot snapshot = new MissionSpeechSnapshot();
        internal SpeechSimConnectTransport(IEnumerable<string> readVariables, MissionSpeechContract contract, Func<long> clock)
        {
            this.clock = clock;
            readyVar = contract.ReadyVar;
            reads = readVariables.Distinct(StringComparer.Ordinal).ToArray();
            writes = new[] { contract.RequestSessionVar, contract.RequestCommandVar, contract.RequestSequenceVar };
        }
        internal bool IsOpen { get { return handle != IntPtr.Zero; } }
        internal void Open()
        {
            if (handle != IntPtr.Zero) throw new InvalidOperationException("Speech simulator link is already open.");
            try
            {
                Check(SimConnect_Open(out handle, "RE Companion voice commands", IntPtr.Zero, 0, IntPtr.Zero, 0));
                foreach (string name in reads) Check(SimConnect_AddToDataDefinition(handle, 1, name, "number", 4, 0, uint.MaxValue));
                for (int i = 0; i < writes.Length; i++) Check(SimConnect_AddToDataDefinition(handle, (uint)i + 2, writes[i], "number", 4, 0, uint.MaxValue));
                Check(SimConnect_AddToDataDefinition(handle, 6, readyVar, "number", 4, 0, uint.MaxValue));
                Check(SimConnect_AddToDataDefinition(handle, 5, LanguageVar, "number", 4, 0, uint.MaxValue));
                // One coherent all-values packet each simulated frame; unchanged values also refresh age.
                Check(SimConnect_RequestDataOnSimObject(handle, 1, 1, 0, 3, 0, 0, 0, 0));
            }
            catch { Dispose(); throw; }
        }
        public MissionSpeechSnapshot Read()
        {
            if (handle == IntPtr.Zero) return new MissionSpeechSnapshot();
            for (int count = 0; count < 256; count++)
            {
                IntPtr data; uint size;
                if (SimConnect_GetNextDispatch(handle, out data, out size) != 0) break;
                if (data == IntPtr.Zero || size < 12) { Dispose(); break; }
                int type = Marshal.ReadInt32(data, 8);
                if (type == 1 || type == 3) { Dispose(); break; }
                if (type != 8) continue;
                if (size < 40 + reads.Length * 8 || Marshal.ReadInt32(data, 12) != 1 ||
                    Marshal.ReadInt32(data, 20) != 1 || Marshal.ReadInt32(data, 36) != reads.Length)
                { Dispose(); throw new InvalidOperationException("Invalid speech bridge telemetry packet."); }
                var values = new Dictionary<string, double>(StringComparer.Ordinal);
                for (int i = 0; i < reads.Length; i++) values.Add(reads[i], BitConverter.Int64BitsToDouble(Marshal.ReadInt64(data, 40 + i * 8)));
                snapshot = new MissionSpeechSnapshot { Connected = true, ReceivedAt = clock(), Values = values };
            }
            return handle == IntPtr.Zero ? new MissionSpeechSnapshot() : snapshot;
        }
        // One value, outside the request handshake; the caller repeats it only when the simulator holds another value.
        // The program's answer to the mission's heartbeat: the ready flag goes from 1 to 2 (the mission sets it back to 1 every few seconds).
        internal void PublishReady(double value)
        {
            if (handle == IntPtr.Zero || !snapshot.Connected) throw new InvalidOperationException("Speech bridge is disconnected.");
            IntPtr memory = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(memory, BitConverter.DoubleToInt64Bits(value));
                Check(SimConnect_SetDataOnSimObject(handle, 6, 0, 0, 1, 8, memory));
            }
            catch { Dispose(); throw; }
            finally { Marshal.FreeHGlobal(memory); }
        }
        internal void PublishLanguage(double value)
        {
            if (handle == IntPtr.Zero || !snapshot.Connected) throw new InvalidOperationException("Speech bridge is disconnected.");
            IntPtr memory = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(memory, BitConverter.DoubleToInt64Bits(value));
                Check(SimConnect_SetDataOnSimObject(handle, 5, 0, 0, 1, 8, memory));
            }
            catch { Dispose(); throw; }
            finally { Marshal.FreeHGlobal(memory); }
        }
        public void Publish(IReadOnlyList<MissionSpeechWrite> request)
        {
            if (handle == IntPtr.Zero || !snapshot.Connected || clock() - snapshot.ReceivedAt > 500 || request.Count != 3)
                throw new InvalidOperationException("Speech bridge is disconnected or stale.");
            for (int i = 0; i < 3; i++)
                if (request[i].Variable != writes[i] || double.IsNaN(request[i].Value) || double.IsInfinity(request[i].Value))
                    throw new InvalidOperationException("Undeclared speech bridge write.");
            IntPtr memory = Marshal.AllocHGlobal(8);
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    Marshal.WriteInt64(memory, BitConverter.DoubleToInt64Bits(request[i].Value));
                    Check(SimConnect_SetDataOnSimObject(handle, (uint)i + 2, 0, 0, 1, 8, memory));
                }
            }
            catch { Dispose(); throw; }
            finally { Marshal.FreeHGlobal(memory); }
        }
        static void Check(int result) { if (result != 0) throw new InvalidOperationException("Speech SimConnect operation failed: " + result); }
        public void Dispose()
        {
            var previous = handle; handle = IntPtr.Zero; snapshot = new MissionSpeechSnapshot();
            if (previous != IntPtr.Zero) SimConnect_Close(previous);
        }
        [DllImport("SimConnect.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        static extern int SimConnect_Open(out IntPtr handle, string name, IntPtr hwnd, uint message, IntPtr signal, uint config);
        [DllImport("SimConnect.dll", CallingConvention = CallingConvention.StdCall)] static extern int SimConnect_Close(IntPtr handle);
        [DllImport("SimConnect.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        static extern int SimConnect_AddToDataDefinition(IntPtr handle, uint define, string name, string units, uint type, float epsilon, uint datum);
        [DllImport("SimConnect.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int SimConnect_RequestDataOnSimObject(IntPtr handle, uint request, uint define, uint obj, uint period, uint flags, uint origin, uint interval, uint limit);
        [DllImport("SimConnect.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int SimConnect_SetDataOnSimObject(IntPtr handle, uint define, uint obj, uint flags, uint count, uint size, IntPtr data);
        [DllImport("SimConnect.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int SimConnect_GetNextDispatch(IntPtr handle, out IntPtr data, out uint size);
    }
}
