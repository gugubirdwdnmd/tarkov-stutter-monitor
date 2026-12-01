using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

sealed class HardwareAlerts
{
    private sealed class Rule
    {
        public readonly string Name;
        public readonly Func<Sample, bool> Matches;
        public int Hits, Misses;
        public bool Active;
        public Rule(string name, Func<Sample, bool> matches) { Name = name; Matches = matches; }
    }

    private readonly Rule[] rules = {
        new Rule("CPU 高温（≥95°C）", s => s.CpuTemp >= 95),
        new Rule("GPU 高温（≥85°C 或热限频）", s => s.GpuTemp >= 85 || s.GpuThermalCap == true),
        new Rule("整机 CPU 满载（≥95%）", s => s.Cpu >= 95),
        new Rule("显存紧张（≥95%）", s => s.TotalVram > 0 && s.Vram >= s.TotalVram * 0.95),
        new Rule("内存紧张并频繁读页", s => s.FreeRam < 1024 && s.PagesIn >= 1000),
        new Rule("磁盘高占用且高延迟", s => s.Disk >= 90 && s.DiskMs >= 20)
    };
    private readonly Queue<string> history = new Queue<string>();
    private int count;
    private double? last;
    public string Active { get; private set; }

    public string Report
    {
        get
        {
            return "硬件预警  " + count + " 次（连续 3 个采样触发，连续 3 个未命中解除；最多保留最近 100 条）"
                + (history.Count == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, history));
        }
    }

    public void Update(Sample sample)
    {
        var active = new List<string>();
        bool gap = last.HasValue && sample.Seconds - last.Value > 2;
        last = sample.Seconds;
        foreach (Rule rule in rules)
        {
            if (gap) rule.Hits = rule.Misses = 0;
            if (rule.Matches(sample))
            {
                rule.Misses = 0;
                if (!rule.Active && ++rule.Hits == 3)
                {
                    rule.Active = true;
                    count++;
                    if (history.Count == 100) history.Dequeue();
                    history.Enqueue(sample.Time.ToString("o") + "  " + rule.Name);
                }
            }
            else
            {
                rule.Hits = 0;
                if (rule.Active && ++rule.Misses == 3) rule.Active = false;
            }
            if (rule.Active) active.Add(rule.Name);
        }
        Active = string.Join(" · ", active);
    }
}

sealed class DisplaySample
{
    public readonly double Seconds;
    public readonly double? Fps, Fps1Low, P99, Worst, GpuBusy, DisplayP99, FreeRam, CpuTemp, GpuTemp, GpuClock,
        Vram, TotalVram, GpuPower, GpuPowerLimit, VramTemp, DiskMs, Disk, Core, Gpu;
    public readonly bool? GpuThermalCap, GpuPowerCap;
    public readonly int Count;
    public readonly string GpuState;

    public DisplaySample(Sample sample)
    {
        Seconds = sample.Seconds;
        Fps = sample.Fps; Fps1Low = sample.Fps1Low; P99 = sample.P99; Worst = sample.Worst;
        GpuBusy = sample.GpuBusy; DisplayP99 = sample.DisplayP99; FreeRam = sample.FreeRam;
        CpuTemp = sample.CpuTemp; GpuTemp = sample.GpuTemp; GpuClock = sample.GpuClock;
        Vram = sample.Vram; TotalVram = sample.TotalVram; GpuPower = sample.GpuPower; GpuPowerLimit = sample.GpuPowerLimit;
        VramTemp = sample.VramTemp; DiskMs = sample.DiskMs; Disk = sample.Disk; Core = sample.Core; Gpu = sample.Gpu;
        GpuThermalCap = sample.GpuThermalCap; GpuPowerCap = sample.GpuPowerCap;
        Count = sample.Count; GpuState = sample.GpuState;
    }
}

sealed class RecordingSnapshot
{
    public readonly DisplaySample Sample;
    public readonly int AutomaticMarks, Marks, Samples;
    public readonly double? LatestAutomaticMark, LatestManualMark;
    public readonly TimeSpan Elapsed;
    public readonly string FrameStatus, GpuStatus, ProcessStatus, AlertStatus;

    public RecordingSnapshot(Session session, DisplaySample sample, int gamePid, double? latestManualMark)
    {
        Sample = sample;
        AutomaticMarks = session.AutomaticMarks; LatestAutomaticMark = session.LatestAutomaticMark;
        Marks = session.Marks; LatestManualMark = latestManualMark; Samples = session.Samples;
        Elapsed = session.Elapsed;
        FrameStatus = session.FrameStatus(gamePid); GpuStatus = session.GpuStatus; ProcessStatus = session.ProcessStatus;
        AlertStatus = session.Alerts.Active;
    }
}

sealed class RecordingResult
{
    public readonly string Folder;
    public readonly Exception Error;
    public RecordingResult(string folder, Exception error) { Folder = folder; Error = error; }
}

sealed class RecordingWorker
{
    private readonly object gate = new object();
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private readonly Queue<long> markers = new Queue<long>();
    private readonly TaskCompletionSource<RecordingResult> completion = new TaskCompletionSource<RecordingResult>();
    private volatile RecordingSnapshot latest;
    private int gamePid;
    private bool stopping;

    public RecordingSnapshot Latest { get { return latest; } }
    public Task<RecordingResult> Completion { get { return completion.Task; } }

    public RecordingWorker(string root, string target, int pid, Func<string, TextWriter> openFrameWriter = null, Task startupCleanup = null)
    {
        gamePid = pid;
        var thread = new Thread(() => Run(root, target, pid, openFrameWriter, startupCleanup)) { IsBackground = true, Name = "Program session sampling" };
        try { thread.Start(); }
        catch { wake.Dispose(); throw; }
    }

    public void UpdateGamePid(int pid) { Volatile.Write(ref gamePid, pid); }

    public bool RequestMark(long timestamp)
    {
        lock (gate)
        {
            if (stopping) return false;
            markers.Enqueue(timestamp);
            wake.Set();
            return true;
        }
    }

    public void RequestStop()
    {
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
            wake.Set();
        }
    }

    private void Run(string root, string target, int initialPid, Func<string, TextWriter> openFrameWriter, Task startupCleanup)
    {
        Session session = null;
        Exception error = null;
        try
        {
            if (startupCleanup != null) startupCleanup.Wait(2000);
            // The sampling thread creates, uses and closes its PDH query and report writers.
            session = new Session(root, target, openFrameWriter, initialPid);
            SampleUntilStopped(session);
        }
        catch (Exception failure) { error = failure; }
        finally
        {
            lock (gate) { stopping = true; wake.Dispose(); }
            if (session != null)
            {
                try { session.Dispose(); }
                catch (Exception failure) { if (error == null) error = failure; }
            }
            completion.SetResult(new RecordingResult(session == null ? null : session.Folder, error));
        }
    }

    private void SampleUntilStopped(Session session)
    {
        long next = Stopwatch.GetTimestamp();
        DisplaySample sample = null;
        int sampledPid = 0;
        double? latestManualMark = null;
        while (true)
        {
            long[] pending;
            bool stop;
            lock (gate)
            {
                pending = markers.ToArray();
                markers.Clear();
                stop = stopping;
            }
            foreach (long marker in pending) latestManualMark = session.Mark(marker);
            if (stop && sample != null) return;

            long now = Stopwatch.GetTimestamp();
            bool sampled = now >= next;
            if (sampled)
            {
                sampledPid = Volatile.Read(ref gamePid);
                sample = new DisplaySample(session.Tick(sampledPid));
                next += Stopwatch.Frequency;
                long finished = Stopwatch.GetTimestamp();
                if (next <= finished) next = finished + Stopwatch.Frequency;
            }
            if (sample != null && (sampled || pending.Length != 0))
                latest = new RecordingSnapshot(session, sample, sampledPid, latestManualMark);
            if (stop) return;

            long remaining = next - Stopwatch.GetTimestamp();
            if (remaining > 0)
                wake.WaitOne(Math.Max(1, (int)(remaining * 1000.0 / Stopwatch.Frequency)));
        }
    }
}
