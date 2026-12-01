using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

sealed class Metrics : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Value; }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr value);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr handle, uint format, IntPtr type, out CounterValue value);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);

    private IntPtr query;
    private readonly IntPtr totalCpu, cpuFrequency, cpuPerformance, diskIdle, diskRead, diskWrite, diskLatency,
        pagesIn, commit, commitLimit, dpc, interrupt, cpuQueue;
    private readonly IntPtr[] cores;

    public Metrics()
    {
        PdhOpenQuery(null, IntPtr.Zero, out query);
        totalCpu = Counter(@"\Processor(_Total)\% Processor Time");
        cpuFrequency = Counter(@"\Processor Information(_Total)\Processor Frequency");
        cpuPerformance = Counter(@"\Processor Information(_Total)\% Processor Performance");
        cores = Enumerable.Range(0, Environment.ProcessorCount)
            .Select(index => Counter(@"\Processor(" + index + @")\% Processor Time")).ToArray();
        diskIdle = Counter(@"\PhysicalDisk(_Total)\% Idle Time");
        diskRead = Counter(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
        diskWrite = Counter(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
        diskLatency = Counter(@"\PhysicalDisk(_Total)\Avg. Disk sec/Transfer");
        pagesIn = Counter(@"\Memory\Pages Input/sec");
        commit = Counter(@"\Memory\Committed Bytes");
        commitLimit = Counter(@"\Memory\Commit Limit");
        dpc = Counter(@"\Processor(_Total)\% DPC Time");
        interrupt = Counter(@"\Processor(_Total)\% Interrupt Time");
        cpuQueue = Counter(@"\System\Processor Queue Length");
        if (query != IntPtr.Zero) PdhCollectQueryData(query);
    }

    private IntPtr Counter(string path)
    {
        IntPtr value;
        return query != IntPtr.Zero && PdhAddEnglishCounter(query, path, IntPtr.Zero, out value) == 0 ? value : IntPtr.Zero;
    }

    private static double? Get(IntPtr handle, bool unbounded = false)
    {
        CounterValue value;
        if (handle == IntPtr.Zero || PdhGetFormattedCounterValue(handle, 0x200u | (unbounded ? 0x8000u : 0u), IntPtr.Zero, out value) != 0
            || value.Status > 1 || double.IsNaN(value.Value) || double.IsInfinity(value.Value)) return null;
        return Math.Max(0, value.Value);
    }

    public Sample Read(int gamePid)
    {
        var result = new Sample { GamePid = gamePid };
        if (query != IntPtr.Zero && PdhCollectQueryData(query) == 0)
        {
            result.Cpu = Get(totalCpu);
            result.Core = cores.Select(counter => Get(counter)).DefaultIfEmpty().Max();
            result.CpuMhz = Get(cpuFrequency);
            result.CpuPerformance = Get(cpuPerformance, true);
            result.CommitMiB = Get(commit) / 1048576;
            result.CommitLimitMiB = Get(commitLimit) / 1048576;
            result.Dpc = Get(dpc);
            result.Interrupt = Get(interrupt);
            result.CpuQueue = Get(cpuQueue);
            double? idle = Get(diskIdle);
            result.Disk = idle.HasValue ? (double?)Math.Max(0, 100 - idle.Value) : null;
            result.Read = Get(diskRead) / 1048576;
            result.Write = Get(diskWrite) / 1048576;
            result.DiskMs = Get(diskLatency) * 1000;
            result.PagesIn = Get(pagesIn);
        }
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
        if (GlobalMemoryStatusEx(ref memory) && memory.Total > 0)
        {
            result.Ram = 100 * (1 - memory.Available / (double)memory.Total);
            result.FreeRam = memory.Available / 1048576d;
            result.TotalRam = memory.Total / 1048576d;
        }
        if (gamePid > 0)
        {
            try
            {
                using (var game = Process.GetProcessById(gamePid))
                {
                    long resident = game.WorkingSet64;
                    if (resident > 0) result.GameRam = resident / 1048576d;
                }
            }
            catch (Win32Exception) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return result;
    }

    public void Dispose()
    {
        if (query != IntPtr.Zero) PdhCloseQuery(query);
        query = IntPtr.Zero;
    }
}

sealed class Sample
{
    public DateTimeOffset Time;
    public double Seconds;
    public int GamePid;
    public double? Fps, P99, Worst, Cpu, Core, Gpu, Vram, TotalVram, GpuTemp, GpuClock, GpuPower,
        Ram, FreeRam, TotalRam, GameRam, PagesIn, Disk, Read, Write, DiskMs;
    public int Count, Over50;
    public string Chain = "";
    public string PowerLine;
    public double? CpuMhz, CpuPerformance, CpuTemp, CpuPower, Fan1, Fan2, GpuController,
        VramTemp, GpuMemoryClock, GpuPowerLimit, GpuFan, GpuBusy, DisplayP99, Fps1Low,
        CommitMiB, CommitLimitMiB, Dpc, Interrupt, CpuQueue;
    public int? Dropped;
    public bool? GpuThermalCap, GpuPowerCap;
    public string TemperatureSource, GpuState, GpuClockReasons;
    public const string Header = "time,session_seconds,game_pid,frame_count,swap_chain,fps,p99_ms,max_ms,frames_over_50ms,cpu_pct,busiest_logical_cpu_pct,gpu_pct,vram_mib,vram_total_mib,gpu_temp_c,gpu_clock_mhz,gpu_power_w,ram_pct,ram_available_mib,ram_total_mib,game_working_set_mib,pages_input_per_second,physical_disk_busy_pct,disk_read_mib_s,disk_write_mib_s,disk_avg_transfer_ms,power_line"
        + ",cpu_freq_mhz,cpu_perf_pct_of_nominal,cpu_temp_c,cpu_temp_source,cpu_package_power_w,fan1_rpm,fan2_rpm,gpu_mem_controller_pct,vram_temp_c,gpu_mem_clock_mhz,gpu_power_limit_w,gpu_fan_pct,gpu_pstate,gpu_clock_reason_bits,gpu_thermal_cap,gpu_power_cap,present_1pct_low_fps,gpu_active_avg_ms,display_p99_ms,dropped_presents"
        + ",system_committed_mib,system_commit_limit_mib,cpu_dpc_pct,cpu_interrupt_pct,cpu_queue";
    public string Csv()
    {
        return string.Join(",", new[] { Time.ToString("o"), N(Seconds), GamePid > 0 ? GamePid.ToString() : "",
            Count.ToString(), Chain, N(Fps), N(P99), N(Worst), Over50.ToString(), N(Cpu), N(Core),
            N(Gpu), N(Vram), N(TotalVram), N(GpuTemp), N(GpuClock), N(GpuPower), N(Ram), N(FreeRam),
            N(TotalRam), N(GameRam), N(PagesIn), N(Disk), N(Read), N(Write), N(DiskMs), PowerLine,
            N(CpuMhz), N(CpuPerformance), N(CpuTemp), TemperatureSource, N(CpuPower), N(Fan1), N(Fan2), N(GpuController),
            N(VramTemp), N(GpuMemoryClock), N(GpuPowerLimit), N(GpuFan), GpuState, GpuClockReasons,
            Bool(GpuThermalCap), Bool(GpuPowerCap), N(Fps1Low), N(GpuBusy), N(DisplayP99), N(Dropped),
            N(CommitMiB), N(CommitLimitMiB), N(Dpc), N(Interrupt), N(CpuQueue) });
    }
    public static string Bool(bool? value) { return value.HasValue ? (value.Value ? "1" : "0") : ""; }
    public static string N(double? number) { return number.HasValue ? number.Value.ToString("0.###", CultureInfo.InvariantCulture) : ""; }
    public static double? Parse(string text)
    {
        double value;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value) && !double.IsInfinity(value) ? (double?)value : null;
    }
}

sealed class Frame
{
    public long Qpc;
    public int Pid;
    public string Chain;
    public double Ms;
    public double? GpuActive, Display;
    public bool? Dropped;
}

sealed class FrameReader
{
    private int time = -1, pid = -1, chain = -1, interval = -1, gpu = -1, display = -1, drop = -1, size;

    public Frame Parse(string text)
    {
        string[] cells = text.Split(',');
        if (cells[0].TrimStart('\uFEFF').Equals("Application", StringComparison.OrdinalIgnoreCase))
        {
            time = Find(cells, "QPCTime");
            pid = Find(cells, "ProcessID");
            chain = Find(cells, "SwapChainAddress");
            interval = Find(cells, "msBetweenPresents");
            gpu = Find(cells, "msGPUActive");
            display = Find(cells, "msBetweenDisplayChange");
            drop = Find(cells, "Dropped");
            size = cells.Length;
            return null;
        }
        long stamp, address;
        int process;
        if (time < 0 || pid < 0 || chain < 0 || interval < 0 || cells.Length != size
            || !long.TryParse(cells[time], NumberStyles.None, CultureInfo.InvariantCulture, out stamp)
            || !int.TryParse(cells[pid], NumberStyles.None, CultureInfo.InvariantCulture, out process)
            || !long.TryParse(cells[chain].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? cells[chain].Substring(2) : cells[chain],
                NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address)) return null;
        double? ms = Sample.Parse(cells[interval]);
        double? busy = gpu >= 0 ? Sample.Parse(cells[gpu]) : null;
        double? shown = display >= 0 ? Sample.Parse(cells[display]) : null;
        bool? lost = drop < 0 ? (bool?)null : cells[drop] == "1" ? true : cells[drop] == "0" ? (bool?)false : null;
        return ms > 0 ? new Frame { Qpc = stamp, Pid = process, Chain = address.ToString("X"), Ms = ms.Value,
            GpuActive = busy > 0 ? busy : null, Display = shown > 0 ? shown : null, Dropped = lost } : null;
    }

    private static int Find(string[] cells, string name)
    {
        return Array.FindIndex(cells, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
    }

    public static void Summarize(Sample result, IEnumerable<Frame> frames, int pid, string chain = null)
    {
        var primary = frames.Where(frame => (pid == 0 || frame.Pid == pid) && (chain == null || chain == frame.Chain))
            .GroupBy(frame => new { frame.Pid, frame.Chain }).OrderByDescending(group => group.Count()).FirstOrDefault();
        if (primary == null) return;
        var values = primary.Select(frame => frame.Ms).OrderBy(ms => ms).ToArray();
        result.Count = values.Length;
        result.Chain = primary.Key.Chain;
        result.Fps = 1000 / values.Average();
        result.P99 = values[(int)Math.Ceiling(values.Length * .99) - 1];
        result.Worst = values.Last();
        result.Over50 = values.Count(ms => ms >= 50);
        if (values.Length >= 100) result.Fps1Low = 1000 / values.Reverse().Take((int)Math.Ceiling(values.Length * .01)).Average();
        result.GpuBusy = primary.Average(frame => frame.GpuActive);
        var display = primary.Where(frame => frame.Display.HasValue).Select(frame => frame.Display.Value).OrderBy(value => value).ToArray();
        if (display.Length > 0) result.DisplayP99 = display[(int)Math.Ceiling(display.Length * .99) - 1];
        if (display.Length > 0 && primary.Any(frame => frame.Dropped.HasValue)) result.Dropped = primary.Count(frame => frame.Dropped == true);
    }
}

sealed class ChildProcessJob : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ChildProcessJob CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(ChildProcessJob job, int infoClass, ref ExtendedLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(ChildProcessJob job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private ChildProcessJob() : base(true) { }
    protected override bool ReleaseHandle() { return CloseHandle(handle); }

    public static ChildProcessJob Create()
    {
        ChildProcessJob job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建子进程 Job Object。");
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = JobObjectLimitKillOnJobClose } };
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf(typeof(ExtendedLimits))))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置子进程退出策略。");
            return job;
        }
        catch { job.Dispose(); throw; }
    }

    public void Add(Process process)
    {
        try
        {
            if (process.HasExited || AssignProcessToJobObject(this, process.Handle)) return;
            int error = Marshal.GetLastWin32Error();
            if (!process.HasExited) throw new Win32Exception(error, "无法将采集子进程加入 Job Object。");
        }
        catch (InvalidOperationException) { if (!process.HasExited) throw; }
    }
}

sealed class Feed : IDisposable
{
    internal readonly Process Process;
    private ChildProcessJob job;
    private string errorLine = "";
    public string ErrorLine { get { return errorLine; } }

    private Feed(Process process) { Process = process; }

    public static Feed Start(string file, string arguments, Action<string> onLine)
    {
        var process = new Process { StartInfo = new ProcessStartInfo(file, arguments) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory } };
        var feed = new Feed(process);
        process.OutputDataReceived += (sender, args) => { if (args.Data != null) onLine(args.Data); };
        process.ErrorDataReceived += (sender, args) => { if (!string.IsNullOrWhiteSpace(args.Data)) feed.errorLine = args.Data.Trim(); };
        try
        {
            feed.job = ChildProcessJob.Create();
            process.Start();
            feed.job.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return feed;
        }
        catch { feed.Dispose(); throw; }
    }

    public void Dispose()
    {
        try
        {
            if (!Process.HasExited) Process.Kill();
            if (Process.WaitForExit(2000)) Process.WaitForExit();
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        finally
        {
            if (job != null) job.Dispose();
            Process.Dispose();
        }
    }
}

sealed class FrameOutput
{
    private const int DefaultCapacity = 16384;
    private readonly object gate = new object();
    private readonly int capacity;
    private List<string> queued = new List<string>();
    private List<string> writing = new List<string>();
    private int pending;
    private long dropped;
    public long Count { get; private set; }
    public long Dropped { get { lock (gate) return dropped; } }

    public FrameOutput(int capacity = DefaultCapacity) { this.capacity = capacity; }

    public void Add(string line)
    {
        lock (gate)
        {
            if (pending >= capacity) { dropped++; return; }
            queued.Add(line);
            pending++;
        }
    }

    // Tick and Dispose are successive owners of the writer. Producers only append to queued.
    public void Flush(TextWriter writer)
    {
        lock (gate)
        {
            List<string> batch = queued;
            queued = writing;
            writing = batch;
        }
        try
        {
            foreach (string line in writing)
            {
                writer.WriteLine(line);
                Count++;
            }
            writer.Flush();
        }
        finally
        {
            lock (gate)
            {
                pending -= writing.Count;
                writing.Clear();
            }
        }
    }

    private sealed class PausedWriter : StringWriter
    {
        private readonly ManualResetEvent entered, released;
        public PausedWriter(ManualResetEvent entered, ManualResetEvent released)
        { this.entered = entered; this.released = released; }
        public override void Flush()
        {
            entered.Set();
            if (!released.WaitOne(6000)) throw new TimeoutException("Fake disk flush did not unblock");
        }
    }

    internal static void Test()
    {
        using (var entered = new ManualResetEvent(false))
        using (var released = new ManualResetEvent(false))
        using (var writer = new PausedWriter(entered, released))
        {
            var output = new FrameOutput(2);
            output.Add("first");
            Task flush = Task.Run(() => output.Flush(writer));
            try
            {
                if (!entered.WaitOne(3000)) throw new TimeoutException("Fake disk flush did not begin");
                if (!Task.Run(() => output.Add("second")).Wait(2000))
                    throw new TimeoutException("Frame producer blocked behind disk flush");
                output.Add("must be dropped");
                if (output.Dropped != 1) throw new InvalidOperationException("Frame buffer limit did not include the in-flight batch");
            }
            finally { released.Set(); flush.Wait(); }
            output.Flush(writer);
            if (output.Count != 2 || writer.ToString() != "first" + writer.NewLine + "second" + writer.NewLine)
                throw new InvalidOperationException("Buffered frames were duplicated, lost, or reordered");
        }
    }
}

sealed class Session : IDisposable
{
    public readonly string Folder;
    public static readonly string Engine = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PresentMon-2.6.0-x64.exe");
    public const string Game = "EscapeFromTarkov";
    private readonly string target;
    private readonly int targetPid;
    private readonly long baseline = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset start = DateTimeOffset.Now;
    private readonly Metrics metrics;
    private readonly CpuTemperatures temperatures;
    private readonly ProcessAudit audit;
    private readonly object gate = new object();
    private readonly List<Frame> recent = new List<Frame>();
    private readonly List<Sample> recentSamples = new List<Sample>();
    private readonly List<StutterWindow> windows = new List<StutterWindow>();
    private readonly FrameReader parser = new FrameReader();
    private readonly FrameOutput frameOutput = new FrameOutput();
    private readonly StreamWriter samples, marks, stutters;
    private readonly TextWriter frames;
    private readonly string traceName = TarkovTraceCleanup.Prefix + Process.GetCurrentProcess().Id + "-" + Guid.NewGuid().ToString("N");
    private readonly Feed present;
    private readonly NvidiaCapture gpu;
    private long lastFrame;
    private long frameCallbackErrors;
    private long lastMarkerQpc;
    private long captureEnd = long.MaxValue;
    private int presentPid;
    private readonly string presentError;
    private volatile IOException frameError;
    private bool disposed;
    public int Marks { get; private set; }
    public int AutomaticMarks { get; private set; }
    public double? LatestAutomaticMark { get; private set; }
    public int Samples { get; private set; }
    public TimeSpan Elapsed { get { return TimeSpan.FromSeconds(Seconds(Math.Min(Stopwatch.GetTimestamp(), Interlocked.Read(ref captureEnd)))); } }
    public string ProcessStatus { get { return audit == null ? "等待进程采样" : audit.Status; } }
    public string GpuStatus { get { return gpu == null ? "GPU 采集不可用" : gpu.Status; } }

    public Session(string root, string target = Game, Func<string, TextWriter> openFrameWriter = null, int targetPid = 0)
    {
        this.target = target;
        this.targetPid = targetPid;
        lastTargetPid = targetPid;
        Folder = Path.Combine(root, start.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 5));
        Directory.CreateDirectory(Folder);
        try
        {
            samples = Open("seconds.csv", Sample.Header);
            const string frameHeader = "time,session_seconds,game_pid,swap_chain,ms_between_presents,ms_gpu_active,ms_between_display_changes,dropped";
            if (openFrameWriter == null) frames = Open("frames.csv", frameHeader);
            else
            {
                frames = openFrameWriter(Path.Combine(Folder, "frames.csv"));
                frames.WriteLine(frameHeader);
                frames.Flush();
            }
            marks = Open("markers.csv", "time,session_seconds,event");
            stutters = Open("stutter_windows.csv", StutterWindow.Header);
            metrics = new Metrics();
            temperatures = new CpuTemperatures();
            audit = new ProcessAudit(Folder, At, Seconds, target);
            WriteInfo("正在录制");
            try
            {
                if (!File.Exists(Engine)) throw new FileNotFoundException("缺少 PresentMon 文件。请先解压整个软件包。");
                string filter = targetPid > 0 ? "--process_id " + targetPid.ToString(CultureInfo.InvariantCulture)
                    : "--process_name \"" + target + ".exe\"";
                present = Feed.Start(Engine, filter + " --v1_metrics --qpc_time --no_track_input"
                    + " --no_console_stats --output_stdout --session_name " + traceName, AcceptFrame);
                presentPid = present.Process.Id;
            }
            catch (Exception problem) { presentError = problem.Message; }
            gpu = new NvidiaCapture(NvidiaTool());
        }
        catch { Dispose(); throw; }
    }

    private static string NvidiaTool()
    {
        string[] paths = { Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe") };
        return paths.FirstOrDefault(File.Exists);
    }

    private StreamWriter Open(string file, string header)
    {
        var writer = new StreamWriter(Path.Combine(Folder, file), false, new UTF8Encoding(false), 16384);
        writer.WriteLine(header);
        writer.Flush();
        return writer;
    }

    private double Seconds(long qpc) { return (qpc - baseline) / (double)Stopwatch.Frequency; }
    private DateTimeOffset At(long qpc) { return start.AddTicks((long)(TimeSpan.TicksPerSecond * Seconds(qpc))); }

    private void AcceptFrame(string text)
    {
        try
        {
            if (frameError != null) return;
            Frame frame = parser.Parse(text);
            if (frame == null || (targetPid > 0 && frame.Pid != targetPid)
                || frame.Qpc < baseline || frame.Qpc > Stopwatch.GetTimestamp() + Stopwatch.Frequency)
                return;
            lock (gate)
            {
                if (frame.Qpc > Interlocked.Read(ref captureEnd)) return;
                frameOutput.Add(string.Join(",", At(frame.Qpc).ToString("o"), Sample.N(Seconds(frame.Qpc)),
                    frame.Pid.ToString(), frame.Chain, Sample.N(frame.Ms), Sample.N(frame.GpuActive),
                    Sample.N(frame.Display), Sample.Bool(frame.Dropped)));
                recent.Add(frame);
                foreach (var window in windows) window.Add(frame);
                lastFrame = Math.Max(lastFrame, frame.Qpc);
            }
        }
        catch (IOException error) { frameError = error; }
        catch (Exception) { Interlocked.Increment(ref frameCallbackErrors); }
    }

    public string FrameStatus(int pid)
    {
        if (present == null) return "帧采集不可用 · " + presentError;
        if (present.Process.HasExited)
        {
            if (present.Process.ExitCode == 6 || present.ErrorLine.IndexOf("access denied", StringComparison.OrdinalIgnoreCase) >= 0)
                return "帧采集权限不足 · 停止后用「管理员模式」重开";
            return "帧采集已停止 · PresentMon 退出码 " + present.Process.ExitCode;
        }
        if (pid <= 0) return "在等塔科夫启动";
        lock (gate)
            return lastFrame > 0 && Stopwatch.GetTimestamp() - lastFrame < 3 * Stopwatch.Frequency
                ? "正在采集塔科夫帧时间" : "已发现塔科夫 · 等待渲染帧";
    }

    public static int FindGame(string name = Game)
    {
        int pid = 0;
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process) { if (pid == 0) pid = process.Id; }
        }
        return pid;
    }

    internal readonly HardwareAlerts Alerts = new HardwareAlerts();
    private int lastTargetPid;

    public Sample Tick(int? currentPid = null)
    {
        int pid = currentPid ?? FindGame(target);
        if (pid > 0) lastTargetPid = pid;
        long now = Stopwatch.GetTimestamp();
        var result = metrics.Read(pid);
        result.Time = At(now);
        result.Seconds = Seconds(now);
        result.PowerLine = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus.ToString();
        temperatures.CopyTo(result, now);
        GpuReading gpuReading = gpu.Last;
        if (gpuReading != null && now - gpuReading.Qpc < 3 * Stopwatch.Frequency) gpuReading.CopyTo(result);
        lock (gate)
        {
            if (frameError != null) throw new IOException("逐帧采集异常，本次录制将保存并停止。", frameError);
            recent.RemoveAll(frame => frame.Qpc < now - (StutterWindow.Before + 2) * Stopwatch.Frequency);
            FrameReader.Summarize(result, recent.Where(frame => frame.Qpc >= now - 2 * Stopwatch.Frequency), pid);
            recentSamples.Add(result);
            recentSamples.RemoveAll(sample => result.Seconds - sample.Seconds > StutterWindow.Radius + 2);
            foreach (var window in windows) window.Add(result);
            DetectLongFrame(result, now);
            FlushWindows(now, false);
        }
        FlushFrames();
        samples.WriteLine(result.Csv());
        samples.Flush();
        Alerts.Update(result);
        Samples++;
        return result;
    }

    private void FlushFrames()
    {
        try { frameOutput.Flush(frames); }
        catch (IOException error)
        {
            frameError = error;
            throw new IOException("逐帧写入失败，本次录制将保存并停止。", error);
        }
    }

    public double Mark(long timestamp)
    {
        long qpc = Math.Max(baseline, timestamp);
        lock (gate) AddMarker(qpc, "stutter");
        Marks++;
        return Seconds(qpc);
    }

    private void DetectLongFrame(Sample sample, long now)
    {
        if (sample.GamePid == 0 || sample.Worst < 45 || sample.Seconds < 8 || now - lastMarkerQpc < 6 * Stopwatch.Frequency)
            return;
        if (!sample.Worst.HasValue || string.IsNullOrEmpty(sample.Chain)) return;
        var candidates = recent.Where(frame => frame.Pid == sample.GamePid && frame.Chain == sample.Chain);
        Frame worst = candidates.Where(frame => frame.Qpc >= now - 2 * Stopwatch.Frequency)
            .OrderByDescending(frame => frame.Ms).FirstOrDefault();
        if (worst == null) return;
        var normal = candidates.Where(frame => frame.Qpc >= now - 7 * Stopwatch.Frequency
            && frame.Qpc < now - 2 * Stopwatch.Frequency).Select(frame => frame.Ms).OrderBy(ms => ms).ToArray();
        if (normal.Length < 30 || worst.Ms < 2.5 * normal[normal.Length / 2]) return;
        AddMarker(worst.Qpc, "frame_spike");
        LatestAutomaticMark = Seconds(worst.Qpc);
        AutomaticMarks++;
    }

    private void AddMarker(long qpc, string type)
    {
        marks.WriteLine(string.Join(",", At(qpc).ToString("o"), Sample.N(Seconds(qpc)), type));
        marks.Flush();
        var window = new StutterWindow(qpc, At(qpc), Seconds(qpc), type);
        foreach (Frame frame in recent) window.Add(frame);
        foreach (Sample sample in recentSamples) window.Add(sample);
        windows.Add(window);
        lastMarkerQpc = qpc;
    }
    private void FlushWindows(long now, bool finish)
    {
        int count = 0;
        foreach (StutterWindow window in windows)
        {
            if (!finish && !window.Ready(now)) break;
            stutters.WriteLine(window.Csv(now));
            count++;
        }
        if (count > 0)
        {
            windows.RemoveRange(0, count);
            stutters.Flush();
        }
    }

    private void WriteInfo(string state)
    {
        GpuReading gpuReading = gpu == null ? null : gpu.Last;
        File.WriteAllText(Path.Combine(Folder, "report.txt"), string.Join(Environment.NewLine, new[] {
            "塔科夫卡顿记录器 1.2", "状态  " + state, "开始  " + start.ToString("o"),
            "记录时长（秒）  " + Sample.N(Elapsed.TotalSeconds), "硬件采样数  " + Samples,
            "手动卡顿标记  " + Marks, "自动长帧标记  " + AutomaticMarks,
            Alerts.Report,
            "单帧记录数  " + frameOutput.Count, "帧写盘队列溢出丢弃数  " + frameOutput.Dropped,
            "CPU  " + Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", ""),
            "NVIDIA GPU  " + (gpuReading == null ? "" : gpuReading.Name + " · 驱动 " + gpuReading.Driver),
            gpu == null ? "" : "NVIDIA 设备列表  " + gpu.Inventory,
            gpu == null ? "" : "NVIDIA 实际采集索引  " + gpu.UsedIndex,
            audit == null ? "" : "游戏 PID 的 GPU Engine LUID  " + audit.GameGpuSummary,
            gpu == null ? "" : "GPU 采集  " + gpu.Diagnostic,
            "逻辑处理器数  " + Environment.ProcessorCount, "采集目标  " + target + ".exe", "目标 PID  " + lastTargetPid,
            "采样程序 PID  " + Process.GetCurrentProcess().Id + " / PresentMon " + presentPid + " / NVIDIA CLI " + (gpu == null ? 0 : gpu.Pid),
            audit == null ? "" : "Windows 进程计数器  " + audit.CounterSet + " · " + audit.Performance,
            "单帧数据见 frames.csv。以 QueryPerformanceCounter 将帧、硬件采样、手动标记对齐。",
            "帧时间指同一交换链相邻两次 Present 的间隔。实时 FPS/P99 取最近约两秒中记录最多的交换链。",
            "1% low 由最慢 1% 帧时间的均值换算，至少 100 帧才显示。GPU Active 为逐帧 GPU 活动时间。",
            "stutter_windows.csv 对手动和自动标记汇总前后各 5 秒，并用之前第 15 至第 5 秒的同一交换链作对照。",
            "自动标记寻找至少 45 毫秒且至少为近期中位帧间隔 2.5 倍的长帧，加载与切出也可能触发。",
            "CPU 温度优先使用已运行的 Libre Hardware Monitor CPU Package，其次读取 Lenovo 固件传感器。",
            "温度和风扇约每两秒更新。无可靠读数时留空。限频标记是 NVIDIA 时钟限制状态的采样值。",
            "进程、各逻辑核、分盘和网卡约 1.5 秒批量采样。通过 process_id 关联进程名称、PID、采样与突增。",
            ProcessAudit.SelectionDescription,
            "进程 CPU 为单核可超过 100% 的用量及整机百分比。进程 I/O 含文件、网络和设备 I/O，配合分盘延迟与吞吐判断。",
            "进程页面错误包含软、硬页面错误。系统 Pages Input/sec 用于判断是否伴随磁盘调页。",
            "GPU 进程占用是该进程最忙 GPU 引擎的占用。网卡值是接口总量。空白为无计数器或数据。",
            "进程突增使用前最多 6 次采样为基线，记录超过阈值与相对增量的项目。突增是时间相关线索。",
            "observer.csv 记录采样处理耗时。进程表可以按上述 PID 区分监控工具的负载。",
            "硬件约每秒抽样。GPU / 显存是第一张 NVIDIA 显卡的全卡值。磁盘值为整机物理盘汇总。",
            "CSV 空值表示未获取指标。磁盘与 CPU 抽样可能无法捕捉短于一秒的瞬时波动。",
            "PresentMon " + (present == null ? presentError ?? "未启动" : present.ErrorLine),
            "非 I/O 帧回调异常次数  " + Interlocked.Read(ref frameCallbackErrors),
            frameError == null ? "" : "帧写入异常  " + frameError.GetType().Name,
            temperatures == null || temperatures.LastError == null ? "" : "CPU 温度采样异常  " + temperatures.LastError,
            "未采集游戏画面、聊天、账号、键鼠输入或游戏服务器数据。" }), new UTF8Encoding(true));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        long ended = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref captureEnd, ended);
        if (present != null)
        {
            try
            {
                if (!present.Process.HasExited)
                {
                    using (var stop = Feed.Start(Engine, "--terminate_existing_session --session_name " + traceName, line => { }))
                        stop.Process.WaitForExit(1200);
                    present.Process.WaitForExit(1200);
                }
            }
            catch (Win32Exception) { }
            finally { present.Dispose(); }
        }
        if (gpu != null) gpu.Dispose();
        if (audit != null) audit.Dispose();
        if (temperatures != null) temperatures.Dispose();
        if (metrics != null) metrics.Dispose();
        try
        {
            if (frames != null && frameError == null)
            {
                try { FlushFrames(); }
                catch (IOException) { /* The report records the failure and closes the remaining files. */ }
            }
            if (stutters != null) FlushWindows(ended, true);
        }
        finally
        {
            if (samples != null) samples.Dispose();
            if (frames != null) frames.Dispose();
            if (marks != null) marks.Dispose();
            if (stutters != null) stutters.Dispose();
        }
        if (Samples > 0) WriteInfo("已停止");
    }

    internal static void TestFrameDrainOnStop(string root)
    {
        string folder;
        using (var capture = new Session(root, "TarkovRecorderTestDummy", targetPid: 74123))
        {
            folder = capture.Folder;
            capture.Tick(0);
            capture.AcceptFrame("Application,ProcessID,SwapChainAddress,msBetweenPresents,QPCTime");
            capture.AcceptFrame("fixture.exe,74123,0xF1,13.75," + Stopwatch.GetTimestamp());
            capture.AcceptFrame("fixture.exe,74124,0xF1,150.0," + Stopwatch.GetTimestamp());
        }
        if (!File.ReadLines(Path.Combine(folder, "frames.csv")).Any(line => line.Contains(",74123,F1,13.75,"))
            || File.ReadLines(Path.Combine(folder, "frames.csv")).Any(line => line.Contains(",74124,"))
            || !File.ReadAllText(Path.Combine(folder, "report.txt")).Contains("帧写盘队列溢出丢弃数  0"))
            throw new InvalidOperationException("Session stop did not drain the frame queue or report drops");
    }
}
