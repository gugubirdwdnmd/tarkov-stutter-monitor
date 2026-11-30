using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

sealed class PdhBatch : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FormattedItem { public IntPtr Name; public uint Status; public double Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    private readonly IntPtr query;
    private IntPtr buffer;
    private uint capacity;
    private static readonly int ItemSize = Marshal.SizeOf(typeof(FormattedItem));

    public PdhBatch() { PdhOpenQuery(null, IntPtr.Zero, out query); }
    public IntPtr Add(string path)
    {
        IntPtr counter;
        return query != IntPtr.Zero && PdhAddEnglishCounter(query, path, IntPtr.Zero, out counter) == 0 ? counter : IntPtr.Zero;
    }
    public bool Collect() { return query != IntPtr.Zero && PdhCollectQueryData(query) == 0; }

    public Dictionary<string, double> Array(IntPtr counter, bool uncapped = false, Action<string> observeInstance = null)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (counter == IntPtr.Zero) return result;
        uint size = capacity, count;
        uint format = 0x200u | (uncapped ? 0x8000u : 0u);
        uint status = PdhGetFormattedCounterArray(counter, format, ref size, out count, buffer);
        if (status == 0x800007D2u && size > 0 && size < 32 * 1024 * 1024)
        {
            if (capacity < size)
            {
                IntPtr next = Marshal.AllocHGlobal((int)size);
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                buffer = next;
                capacity = size;
            }
            status = PdhGetFormattedCounterArray(counter, format, ref size, out count, buffer);
        }
        if (status != 0 || count > capacity / ItemSize) return result;
        for (int i = 0; i < count; i++)
        {
            var item = (FormattedItem)Marshal.PtrToStructure(IntPtr.Add(buffer, i * ItemSize), typeof(FormattedItem));
            if (item.Name == IntPtr.Zero) continue;
            bool valid = item.Status <= 1 && !double.IsNaN(item.Value) && !double.IsInfinity(item.Value);
            if (!valid && observeInstance == null) continue;
            string name = Marshal.PtrToStringUni(item.Name);
            if (observeInstance != null) observeInstance(name);
            if (valid) result[name] = Math.Max(0, item.Value);
        }
        return result;
    }
    public void Dispose()
    {
        if (query != IntPtr.Zero) PdhCloseQuery(query);
        if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
    }
}

sealed class ProcessAudit : IDisposable
{
    private sealed class Entry
    {
        public int Id, Pid;
        public string Name;
        public bool Game, Spike;
        public double? Cpu, Read, Write, Gpu, Private, Faults, GpuMemory, Working, Age;
        public double? Io { get { return !Read.HasValue && !Write.HasValue ? null : (double?)((Read ?? 0) + (Write ?? 0)); } }
    }

    private const int TopPerMetric = 8;
    private const string RuleVersion = "v1";
    private const int HoldBatches = 10;
    private const double CpuFloor = 6, IoFloor = .1, GpuFloor = 2, CommitFloor = 256, FaultFloor = 150;
    private readonly string target;
    private readonly SelectionHold selectionHold = new SelectionHold();
    private readonly GameGpuEngines gameGpuEngines = new GameGpuEngines();
    private sealed class Series
    {
        private readonly Queue<Entry> samples = new Queue<Entry>();
        public int Count { get { return samples.Count; } }
        public double? Avg(Func<Entry, double?> select) { return samples.Average(select); }
        public void Add(Entry row) { samples.Enqueue(row); if (samples.Count > 6) samples.Dequeue(); }
    }

    private readonly PdhBatch counters = new PdhBatch();
    private readonly IntPtr processId, cpu, working, memory, read, write, faults, processAge, gpu, gpuMemory;
    private readonly IntPtr diskIdle, diskLatency, diskQueue, diskRead, diskWrite, netIn, netOut, netDropIn, netDropOut;
    private readonly IntPtr coreFreq, coreActual, corePerf, coreUsage, coreLimit, coreLimitFlags;
    private readonly StreamWriter index, rows, spikes, devices, cores, performance;
    private readonly Func<long, DateTimeOffset> timestamp;
    private readonly Func<long, double> seconds;
    private readonly Timer timer;
    private int running, batches, errors, nextId;
    private long elapsedTicks;
    private Dictionary<int, Entry> previous = new Dictionary<int, Entry>();
    private readonly Dictionary<int, Series> histories = new Dictionary<int, Series>();
    private int gpuBatches;
    private volatile string status = "正在等候进程采样";
    private volatile string gameGpuSummary = "无记录";
    public string Status { get { return status; } }
    public string GameGpuSummary { get { return gameGpuSummary; } }
    public string Performance
    {
        get
        {
            return "进程批次 " + batches + " · GPU 进程批次 " + gpuBatches + " · 采样错误 " + errors
                + " · 平均整批处理 " + Sample.N(batches > 0 ? elapsedTicks * 1000.0 / Stopwatch.Frequency / batches : (double?)null) + " ms";
        }
    }
    public readonly string CounterSet;
    public static string SelectionDescription
    {
        get
        {
            return "进程采样已筛选 · 规则 " + RuleVersion + " · 各指标 Top " + TopPerMetric
                + " · 入选至少写 " + HoldBatches + " 批（含当批，进程仍可见时）"
                + " · 低限 CPU " + F(CpuFloor) + "%/单核、I/O " + F(IoFloor) + " MiB/s、GPU " + F(GpuFloor)
                + "%、私有提交 " + F(CommitFloor) + " MiB、页面错误 " + F(FaultFloor) + "/s"
                + " · 游戏和突增始终写入，全进程仍参与突增检测";
        }
    }

    public ProcessAudit(string folder, Func<long, DateTimeOffset> timestamp, Func<long, double> seconds, string target)
    {
        this.timestamp = timestamp;
        this.seconds = seconds;
        this.target = target;
        try
        {
            IntPtr modern = counters.Add(@"\Process V2(*)\Process ID");
            CounterSet = modern != IntPtr.Zero ? "Process V2" : "Process";
            processId = modern != IntPtr.Zero ? modern : ProcessCounter("ID Process");
            cpu = ProcessCounter("% Processor Time");
            working = ProcessCounter("Working Set - Private");
            memory = ProcessCounter("Private Bytes");
            read = ProcessCounter("IO Read Bytes/sec");
            write = ProcessCounter("IO Write Bytes/sec");
            faults = ProcessCounter("Page Faults/sec");
            processAge = ProcessCounter("Elapsed Time");
            gpu = counters.Add(@"\GPU Engine(*)\Utilization Percentage");
            gpuMemory = counters.Add(@"\GPU Process Memory(*)\Dedicated Usage");
            diskIdle = counters.Add(@"\PhysicalDisk(*)\% Idle Time");
            diskLatency = counters.Add(@"\PhysicalDisk(*)\Avg. Disk sec/Transfer");
            diskQueue = counters.Add(@"\PhysicalDisk(*)\Current Disk Queue Length");
            diskRead = counters.Add(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
            diskWrite = counters.Add(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
            netIn = counters.Add(@"\Network Interface(*)\Bytes Received/sec");
            netOut = counters.Add(@"\Network Interface(*)\Bytes Sent/sec");
            netDropIn = counters.Add(@"\Network Interface(*)\Packets Received Errors");
            netDropOut = counters.Add(@"\Network Interface(*)\Packets Outbound Errors");
            coreFreq = counters.Add(@"\Processor Information(*)\Processor Frequency");
            coreActual = counters.Add(@"\Processor Information(*)\Actual Frequency");
            corePerf = counters.Add(@"\Processor Information(*)\% Processor Performance");
            coreUsage = counters.Add(@"\Processor Information(*)\% Processor Time");
            coreLimit = counters.Add(@"\Processor Information(*)\% Performance Limit");
            coreLimitFlags = counters.Add(@"\Processor Information(*)\Performance Limit Flags");
            index = Open(folder, "process_index.csv", "process_id,pid,image_name,first_seen_time,first_seen_seconds");
            rows = Open(folder, "process_samples.csv", "time,session_seconds,process_id,cpu_pct_one_core,cpu_pct_machine,private_working_set_mib,private_commit_mib,io_read_mib_s,io_write_mib_s,page_faults_s,busiest_gpu_engine_pct,gpu_dedicated_mib");
            spikes = Open(folder, "process_spikes.csv", "time,session_seconds,process_id,pid,image_name,metric,observed,baseline,delta");
            devices = Open(folder, "devices.csv", "time,session_seconds,type,device,busy_pct,avg_transfer_ms,queue,read_or_rx_mib_s,write_or_tx_mib_s,rx_error_total,tx_error_total");
            cores = Open(folder, "cpu_cores.csv", "time,session_seconds,processor_group_and_index,cpu_pct,reported_mhz,actual_mhz,performance_pct_of_nominal,performance_limit_pct,performance_limit_flags");
            performance = Open(folder, "observer.csv", "time,session_seconds,process_count,process_gpu_count,process_pipeline_ms");
            timer = new Timer(Poll, null, 0, 1500);
        }
        catch { Dispose(); throw; }
    }

    private IntPtr ProcessCounter(string name)
    { return counters.Add("\\" + CounterSet + "(*)\\" + name); }

    private static StreamWriter Open(string folder, string name, string header)
    {
        var writer = new StreamWriter(Path.Combine(folder, name), false, new UTF8Encoding(false), 32768);
        writer.WriteLine(header);
        writer.Flush();
        return writer;
    }

    private static double? Value(Dictionary<string, double> values, string name)
    { double result; return values.TryGetValue(name, out result) ? (double?)result : null; }

    private static string Quote(string name) { return "\"" + name.Replace("\"", "\"\"") + "\""; }
    private static string F(double? value) { return Sample.N(value); }

    private void Poll(object ignored)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) return;
        try
        {
            long now = Stopwatch.GetTimestamp();
            if (!counters.Collect()) { errors++; status = "进程计数器暂不可用"; return; }
            string prefix = timestamp(now).ToString("o") + "," + F(seconds(now)) + ",";
            int count, gpuCount;
            ReadProcesses(prefix, out count, out gpuCount);
            ReadDevices(prefix);
            ReadCores(prefix);
            if (batches % 5 == 0) Flush();
            long duration = Stopwatch.GetTimestamp() - now;
            elapsedTicks += duration;
            batches++;
            if (gpuCount > 0) gpuBatches++;
            performance.WriteLine(prefix + count + "," + gpuCount + "," + F(duration * 1000.0 / Stopwatch.Frequency));
        }
        catch (Exception error)
        {
            errors++;
            status = "系统进程采样异常 · " + error.GetType().Name;
        }
        finally { Volatile.Write(ref running, 0); }
    }

    private void ReadProcesses(string prefix, out int count, out int gpuCount)
    {
        var ids = counters.Array(processId);
        var cpuAll = counters.Array(cpu, true);
        var readAll = counters.Array(read);
        var writeAll = counters.Array(write);
        var ram = counters.Array(working);
        var commit = counters.Array(memory);
        var faultsAll = counters.Array(faults);
        var ages = counters.Array(processAge);
        var gamePids = new HashSet<int>(ids.Where(entry => entry.Value > 0
            && IsGameName(ProcessName(entry.Key, (int)entry.Value), target)).Select(entry => (int)entry.Value));
        bool newLuid = false;
        Action<string> observeGpu = null;
        if (gamePids.Count > 0) observeGpu = name => { newLuid |= gameGpuEngines.Observe(name, gamePids); };
        var gpuAll = PerPid(counters.Array(gpu, false, observeGpu), false);
        if (newLuid) gameGpuSummary = gameGpuEngines.Describe();
        var gpuRam = PerPid(counters.Array(gpuMemory), true);
        var current = new Dictionary<int, Entry>();
        gpuCount = 0;
        foreach (var item in ids)
        {
            int pid = (int)item.Value;
            if (pid <= 0 || item.Key == "_Total" || current.ContainsKey(pid)) continue;
            string name = ProcessName(item.Key, pid);
            Entry old;
            double? age = Value(ages, item.Key);
            bool continuing = previous.TryGetValue(pid, out old) && old.Name == name
                && !(age < old.Age - .25);
            var row = new Entry { Pid = pid, Id = continuing ? old.Id : ++nextId, Name = name,
                Working = Value(ram, item.Key) / 1048576, Private = Value(commit, item.Key) / 1048576, Age = age,
                Game = IsGameName(name, target) };
            double val;
            row.Gpu = gpuAll.TryGetValue(pid, out val) ? (double?)val : null;
            row.GpuMemory = gpuRam.TryGetValue(pid, out val) ? (double?)(val / 1048576) : null;
            if (row.Gpu.HasValue) gpuCount++;
            if (continuing)
            {
                row.Cpu = Value(cpuAll, item.Key);
                row.Read = Value(readAll, item.Key) / 1048576;
                row.Write = Value(writeAll, item.Key) / 1048576;
                row.Faults = Value(faultsAll, item.Key);
            }
            else index.WriteLine(row.Id + "," + pid + "," + Quote(name) + "," + prefix.TrimEnd(','));
            current.Add(pid, row);
            row.Spike = IdentifySpikes(prefix, row);
        }
        HashSet<int> selected = SelectProcesses(current.Values);
        selectionHold.IncludeHeld(selected);
        foreach (Entry row in current.Values)
        {
            if (!selected.Contains(row.Id)) continue;
            rows.WriteLine(prefix + string.Join(",", row.Id.ToString(), F(row.Cpu), F(row.Cpu / Environment.ProcessorCount),
                F(row.Working), F(row.Private), F(row.Read), F(row.Write), F(row.Faults), F(row.Gpu), F(row.GpuMemory)));
        }
        foreach (Entry entry in previous.Values)
        {
            Entry still;
            if (!current.TryGetValue(entry.Pid, out still) || still.Id != entry.Id) histories.Remove(entry.Id);
        }
        previous = current;
        count = current.Count;
        var busiest = current.Values.Where(row => row.Cpu.HasValue).OrderByDescending(row => row.Cpu).FirstOrDefault();
        var io = current.Values.Where(row => row.Io > .05).OrderByDescending(row => row.Io).FirstOrDefault();
        status = count == 0 ? "进程计数器暂不可用" :
            "进程 " + count + (busiest == null ? "" : "  ·  CPU " + busiest.Name + " " + F(busiest.Cpu / Environment.ProcessorCount) + "%")
            + (io == null ? "" : "  ·  I/O " + io.Name + " " + F(io.Io) + " MiB/s");
    }

    private static string ProcessName(string instance, int pid)
    {
        string suffix = ":" + pid;
        return instance.EndsWith(suffix, StringComparison.Ordinal) ? instance.Substring(0, instance.Length - suffix.Length) : instance;
    }

    private static bool IsGameName(string name, string target)
    {
        int marker = name.LastIndexOf('#'), ordinal;
        if (marker >= 0 && int.TryParse(name.Substring(marker + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ordinal))
            name = name.Substring(0, marker);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        return string.Equals(name, target, StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<int> SelectProcesses(IEnumerable<Entry> entries)
    {
        var keep = new HashSet<int>(entries.Where(row => row.Game || row.Spike).Select(row => row.Id));
        AddTop(keep, entries, row => row.Cpu, CpuFloor);
        AddTop(keep, entries, row => row.Io, IoFloor);
        AddTop(keep, entries, row => row.Gpu, GpuFloor);
        AddTop(keep, entries, row => row.Private, CommitFloor);
        AddTop(keep, entries, row => row.Faults, FaultFloor);
        return keep;
    }

    private static void AddTop(HashSet<int> keep, IEnumerable<Entry> entries, Func<Entry, double?> metric, double floor)
    {
        foreach (int id in entries.Select(row => new { row.Id, Value = metric(row) })
            .Where(row => row.Value >= floor).OrderByDescending(row => row.Value).ThenBy(row => row.Id)
            .Take(TopPerMetric).Select(row => row.Id))
            keep.Add(id);
    }

    private sealed class SelectionHold
    {
        private readonly Dictionary<int, long> through = new Dictionary<int, long>();
        private long batch;

        public void IncludeHeld(HashSet<int> selected)
        {
            batch++;
            foreach (int id in selected) through[id] = batch + HoldBatches - 1;
            foreach (var pair in through.ToArray())
            {
                if (pair.Value < batch) through.Remove(pair.Key);
                else selected.Add(pair.Key);
            }
        }
    }

    internal static void TestSelection()
    {
        var entries = Enumerable.Range(1, 9).Reverse().Select(id => new Entry { Id = id, Cpu = CpuFloor }).ToList();
        entries.AddRange(new[] { new Entry { Id = 11, Game = true }, new Entry { Id = 12, Spike = true },
            new Entry { Id = 13, Read = .06, Write = .04 }, new Entry { Id = 14, Gpu = GpuFloor },
            new Entry { Id = 15, Private = CommitFloor }, new Entry { Id = 16, Faults = FaultFloor },
            new Entry { Id = 17, Cpu = CpuFloor - .01 } });
        if (!SelectProcesses(entries).SetEquals(Enumerable.Range(1, 8).Concat(Enumerable.Range(11, 6)))
            || !IsGameName("EscapeFromTarkov.EXE#1", Session.Game)
            || IsGameName("EscapeFromTarkovLauncher", Session.Game))
            throw new InvalidOperationException("Top-N, thresholds, ties, or mandatory process selection failed");

        var hold = new SelectionHold();
        for (int i = 0; i < 16; i++)
        {
            var selected = new HashSet<int>();
            if (i == 0) selected.Add(1);
            if (i == 0 || i == 5) selected.Add(2);
            hold.IncludeHeld(selected);
            if (selected.Contains(1) != (i < 10) || selected.Contains(2) != (i < 15))
                throw new InvalidOperationException("Ten-batch hold or renewal failed");
        }
    }

    private bool IdentifySpikes(string prefix, Entry row)
    {
        Series history;
        if (!histories.TryGetValue(row.Id, out history)) histories.Add(row.Id, history = new Series());
        bool found = false;
        if (history.Count >= 3)
        {
            string identity = prefix + row.Id + "," + row.Pid + "," + Quote(row.Name) + ",";
            found |= Spike(identity, "cpu_pct_one_core", row.Cpu, history.Avg(sample => sample.Cpu), 18);
            found |= Spike(identity, "process_io_mib_s", row.Io, history.Avg(sample => sample.Io), 6);
            found |= Spike(identity, "gpu_engine_pct", row.Gpu, history.Avg(sample => sample.Gpu ?? 0), 15);
            found |= Spike(identity, "private_commit_mib", row.Private, history.Avg(sample => sample.Private), 64);
            found |= Spike(identity, "page_faults_s", row.Faults, history.Avg(sample => sample.Faults), 200);
        }
        history.Add(row);
        return found;
    }

    private bool Spike(string identity, string metric, double? observed, double? baseline, double floor)
    {
        double? delta = observed - baseline;
        if (delta >= floor && delta >= baseline * .30)
        {
            spikes.WriteLine(identity + metric + "," + F(observed) + "," + F(baseline) + "," + F(delta));
            return true;
        }
        return false;
    }

    private static Dictionary<int, double> PerPid(Dictionary<string, double> source, bool sum)
    {
        var values = new Dictionary<int, double>();
        foreach (var item in source)
        {
            int pid, end;
            if (!TryGpuPid(item.Key, out pid, out end)) continue;
            double existing;
            values.TryGetValue(pid, out existing);
            values[pid] = sum ? item.Value + existing : Math.Max(item.Value, existing);
        }
        return values;
    }

    private static bool TryGpuPid(string name, out int pid, out int end)
    {
        pid = 0;
        end = name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase) ? name.IndexOf('_', 4) : -1;
        return end > 4 && int.TryParse(name.Substring(4, end - 4), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
    }

    private sealed class GameGpuEngines
    {
        private readonly SortedDictionary<int, SortedSet<string>> seen = new SortedDictionary<int, SortedSet<string>>();

        public bool Observe(string instance, HashSet<int> gamePids)
        {
            int pid, end;
            const string label = "_luid_";
            if (!TryGpuPid(instance, out pid, out end) || !gamePids.Contains(pid)
                || instance.IndexOf(label, end, StringComparison.OrdinalIgnoreCase) != end) return false;

            int start = end + label.Length;
            int separator = instance.IndexOf('_', start);
            if (separator < 0) return false;
            int tail = instance.IndexOf('_', separator + 1);
            if (tail < 0) return false;
            uint high, low;
            if (!TryHexWord(instance.Substring(start, separator - start), out high)
                || !TryHexWord(instance.Substring(separator + 1, tail - separator - 1), out low)) return false;

            SortedSet<string> luids;
            if (!seen.TryGetValue(pid, out luids)) seen.Add(pid, luids = new SortedSet<string>(StringComparer.Ordinal));
            return luids.Add("0x" + high.ToString("X8") + "_0x" + low.ToString("X8"));
        }

        private static bool TryHexWord(string value, out uint word)
        {
            word = 0;
            return value.Length > 2 && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out word);
        }

        public string Describe()
        {
            return string.Join(" | ", seen.Select(entry => "PID " + entry.Key + "：" + string.Join(", ", entry.Value)));
        }
    }

    internal static void TestGpuEngineIdentity()
    {
        var engine = new GameGpuEngines();
        var game = new HashSet<int> { 42, 57 };
        if (!engine.Observe("pid_42_luid_0x00000000_0x000121fe_phys_0_eng_0_engtype_3d", game)
            || engine.Observe("pid_42_luid_0x00000000_0x000121FE_phys_0_eng_10_engtype_copy", game)
            || !engine.Observe("pid_42_luid_0x00000000_0x00012000_phys_0_eng_2_engtype_3d", game)
            || !engine.Observe("pid_57_luid_0x00000000_0x000121fe_phys_0_eng_0_engtype_3d", game)
            || engine.Observe("pid_99_luid_0x00000000_0x00012999_phys_0_eng_0_engtype_3d", game)
            || engine.Observe("pid_57_luid_0x00000000_broken_phys_0_eng_0_engtype_3d", game)
            || engine.Describe() != "PID 42：0x00000000_0x00012000, 0x00000000_0x000121FE | PID 57：0x00000000_0x000121FE")
            throw new InvalidOperationException("Game GPU Engine LUID grouping, deduplication or PID filtering failed");
    }

    private void ReadDevices(string prefix)
    {
        var idle = counters.Array(diskIdle);
        var latency = counters.Array(diskLatency, true);
        var queue = counters.Array(diskQueue, true);
        var read = counters.Array(diskRead);
        var write = counters.Array(diskWrite);
        foreach (var item in idle.Where(row => row.Key != "_Total"))
            devices.WriteLine(prefix + "disk," + Quote(item.Key) + "," + string.Join(",", F(Math.Min(100, Math.Max(0, 100 - item.Value))),
                F(Value(latency, item.Key) * 1000), F(Value(queue, item.Key)), F(Value(read, item.Key) / 1048576),
                F(Value(write, item.Key) / 1048576), "", ""));
        var inbound = counters.Array(netIn);
        var outbound = counters.Array(netOut);
        var errorsIn = counters.Array(netDropIn);
        var errorsOut = counters.Array(netDropOut);
        foreach (string name in inbound.Keys.Union(outbound.Keys))
            devices.WriteLine(NetworkRow(prefix, name, Value(inbound, name) / 1048576,
                Value(outbound, name) / 1048576, Value(errorsIn, name), Value(errorsOut, name)));
    }

    internal static string NetworkRow(string prefix, string name, double? rx, double? tx, double? rxErrors, double? txErrors)
    {
        return prefix + string.Join(",", "network", Quote(name), "", "", "",
            F(rx), F(tx), F(rxErrors), F(txErrors));
    }

    private void ReadCores(string prefix)
    {
        var usage = counters.Array(coreUsage);
        var freq = counters.Array(coreFreq);
        var actual = counters.Array(coreActual);
        var relative = counters.Array(corePerf, true);
        var limit = counters.Array(coreLimit, true);
        var flags = counters.Array(coreLimitFlags, true);
        foreach (string key in usage.Keys.Union(freq.Keys).Where(key => !key.EndsWith("_Total", StringComparison.OrdinalIgnoreCase)))
            cores.WriteLine(prefix + Quote(key) + "," + string.Join(",", F(Value(usage, key)),
                F(Value(freq, key)), F(Value(actual, key)), F(Value(relative, key)), F(Value(limit, key)), F(Value(flags, key))));
    }

    private void Flush()
    {
        foreach (StreamWriter writer in new[] { index, rows, spikes, devices, cores, performance }) writer.Flush();
    }

    public void Dispose()
    {
        if (timer != null)
        {
            using (var stopped = new ManualResetEvent(false))
                if (timer.Dispose(stopped)) stopped.WaitOne();
        }
        counters.Dispose();
        foreach (StreamWriter writer in new[] { index, rows, spikes, devices, cores, performance })
            if (writer != null) writer.Dispose();
    }
}
