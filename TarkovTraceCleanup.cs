using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

static class TarkovTraceCleanup
{
    public const string Prefix = "TarkovMonitor-";
    private const int NameLength = 1024;
    private const uint MoreData = 234;
    private const uint StopSession = 1;
    private static readonly int PropertySize = Marshal.SizeOf(typeof(TraceProperties));
    private static readonly byte[] EmptyBuffer = new byte[PropertySize + NameLength * 4];

    [StructLayout(LayoutKind.Sequential)]
    private struct WnodeHeader
    {
        public uint BufferSize, ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceProperties
    {
        public WnodeHeader Wnode;
        public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset, LoggerNameOffset;
    }

    [DllImport("advapi32.dll", EntryPoint = "QueryAllTracesW", ExactSpelling = true)]
    private static extern uint QueryAllTraces([In, Out] IntPtr[] properties, uint capacity, out uint count);

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTrace(ulong id, string session, IntPtr properties, uint operation);

    private static void Initialize(IntPtr buffer)
    {
        Marshal.Copy(EmptyBuffer, 0, buffer, EmptyBuffer.Length);
        var properties = new TraceProperties {
            Wnode = new WnodeHeader { BufferSize = (uint)EmptyBuffer.Length },
            LoggerNameOffset = (uint)PropertySize,
            LogFileNameOffset = (uint)(PropertySize + NameLength * 2)
        };
        Marshal.StructureToPtr(properties, buffer, false);
    }

    public static void Run()
    {
        try
        {
            uint status;
            IList<string> names = QueryNames(out status);
            if (status != 0 && status != MoreData)
                Trace.TraceWarning("ETW startup enumeration returned " + status);
            if (names.Count == 0) return;
            IntPtr properties = Marshal.AllocHGlobal(EmptyBuffer.Length);
            try
            {
                foreach (string name in names)
                {
                    if (!ShouldStop(name, OwnerIsRunning)) continue;
                    Initialize(properties);
                    uint stopped = ControlTrace(0, name, properties, StopSession);
                    if (stopped != 0 && stopped != 4201)
                        Trace.TraceWarning("Stopping a stale recorder ETW session returned " + stopped);
                }
            }
            finally { Marshal.FreeHGlobal(properties); }
        }
        catch (Exception error) { Trace.TraceWarning("ETW startup cleanup failed: " + error.GetType().Name); }
    }

    private static IList<string> QueryNames(out uint status)
    {
        int capacity = 64;
        while (true)
        {
            var pointers = new IntPtr[capacity];
            IntPtr memory = Marshal.AllocHGlobal(capacity * EmptyBuffer.Length);
            try
            {
                for (int i = 0; i < capacity; i++)
                {
                    pointers[i] = IntPtr.Add(memory, i * EmptyBuffer.Length);
                    Initialize(pointers[i]);
                }
                uint count;
                status = QueryAllTraces(pointers, (uint)capacity, out count);
                if (status == MoreData && count > capacity && count <= 1024)
                {
                    capacity = (int)count;
                    continue;
                }
                var names = new List<string>();
                if (status != 0 && status != MoreData) return names;
                int limit = (int)Math.Min((uint)capacity, count);
                for (int i = 0; i < limit; i++)
                {
                    var properties = (TraceProperties)Marshal.PtrToStructure(pointers[i], typeof(TraceProperties));
                    uint offset = properties.LoggerNameOffset;
                    if (offset < PropertySize || offset >= EmptyBuffer.Length || (offset & 1) != 0) continue;
                    int chars = Math.Min(NameLength, (EmptyBuffer.Length - (int)offset) / 2);
                    string raw = Marshal.PtrToStringUni(IntPtr.Add(pointers[i], (int)offset), chars);
                    int end = raw.IndexOf('\0');
                    if (end > 0) names.Add(raw.Substring(0, end));
                }
                return names;
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
    }

    private static bool ShouldStop(string name, Func<int, bool> ownerIsRunning)
    {
        if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        int separator = name.IndexOf('-', Prefix.Length);
        int pid;
        Guid token;
        return separator > Prefix.Length
            && int.TryParse(name.Substring(Prefix.Length, separator - Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out pid)
            && pid > 0
            && Guid.TryParseExact(name.Substring(separator + 1), "N", out token)
            && !ownerIsRunning(pid);
    }

    private static bool OwnerIsRunning(int pid)
    {
        try { using (var owner = Process.GetProcessById(pid)) return !owner.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    internal static string Test()
    {
        const string token = "00000000000000000000000000000001";
        if (!ShouldStop(Prefix + "42-" + token, pid => false)
            || ShouldStop(Prefix + "42-" + token, pid => pid == 42)
            || ShouldStop(Prefix + "0-" + token, pid => false)
            || ShouldStop(Prefix + "42-not-a-token", pid => false)
            || ShouldStop("PresentMon-42-" + token, pid => false))
            throw new InvalidOperationException("ETW cleanup accepted a live or unrelated session");
        uint status;
        int count = QueryNames(out status).Count;
        return "Stale ETW name / live owner checks: PASS; native enumeration code " + status + ", visible sessions " + count;
    }
}
