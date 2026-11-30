using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

sealed class CpuTemperatures : IDisposable
{
    private sealed class Reading
    {
        public double? Temperature, Fan1, Fan2, Power;
        public string Source;
        public long Qpc;
    }

    private readonly Timer timer;
    private int sampling;
    private volatile Reading last;
    private volatile string lastError;
    public string LastError { get { return lastError; } }

    public CpuTemperatures()
    {
        timer = new Timer(Refresh, null, 0, 2000);
    }

    public void CopyTo(Sample sample, long now)
    {
        Reading value = last;
        if (value == null || now - value.Qpc > Stopwatch.Frequency * 5) return;
        sample.CpuTemp = value.Temperature;
        sample.CpuPower = value.Power;
        sample.Fan1 = value.Fan1;
        sample.Fan2 = value.Fan2;
        sample.TemperatureSource = value.Source;
    }

    private void Refresh(object unused)
    {
        if (Interlocked.Exchange(ref sampling, 1) != 0) return;
        try
        {
            var value = ReadLenovo();
            var provider = ReadLibre();
            if (provider.Temperature.HasValue)
            {
                value.Temperature = provider.Temperature;
                value.Source = provider.Source;
            }
            value.Power = provider.Power;
            value.Qpc = Stopwatch.GetTimestamp();
            last = value;
            lastError = null;
        }
        catch (Exception error)
        {
            last = null;
            lastError = error.GetType().Name;
        }
        finally { Volatile.Write(ref sampling, 0); }
    }

    private static Reading ReadLenovo()
    {
        var value = new Reading();
        try
        {
            using (var query = Search(@"root\wmi", "SELECT * FROM LENOVO_GAMEZONE_DATA"))
            using (var devices = query.Get())
            {
                foreach (ManagementObject device in devices)
                {
                    using (device)
                    {
                        value.Temperature = Firmware(device, "GetCPUTemp", 1, 125);
                        value.Fan1 = Firmware(device, "GetFan1Speed", 0, 10000);
                        value.Fan2 = Firmware(device, "GetFan2Speed", 0, 10000);
                        if (value.Temperature.HasValue) value.Source = "LenovoFirmware";
                    }
                    break;
                }
            }
        }
        catch (ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Runtime.InteropServices.COMException) { }
        return value;
    }

    private static double? Firmware(ManagementObject device, string method, int min, int max)
    {
        try
        {
            using (ManagementBaseObject result = device.InvokeMethod(method, null, new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(1) }))
            {
                object raw = result == null ? null : result["Data"];
                double? value = Sample.Parse(Convert.ToString(raw, CultureInfo.InvariantCulture));
                return value >= min && value <= max ? value : null;
            }
        }
        catch (ManagementException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    private static Reading ReadLibre()
    {
        var value = new Reading();
        try
        {
            using (var query = Search(@"root\LibreHardwareMonitor", "SELECT Identifier,SensorType,Value FROM Sensor WHERE Name='CPU Package'"))
            using (var sensors = query.Get())
            {
                foreach (ManagementObject sensor in sensors)
                {
                    using (sensor)
                    {
                        string id = Convert.ToString(sensor["Identifier"]);
                        if (!id.StartsWith("/intelcpu/", StringComparison.OrdinalIgnoreCase)
                            && !id.StartsWith("/amdcpu/", StringComparison.OrdinalIgnoreCase)
                            && !id.StartsWith("/amd", StringComparison.OrdinalIgnoreCase)) continue;
                        double? reading = Sample.Parse(Convert.ToString(sensor["Value"], CultureInfo.InvariantCulture));
                        if (Convert.ToString(sensor["SensorType"]) == "Temperature" && reading > 0 && reading <= 125)
                        {
                            value.Temperature = reading;
                            value.Source = "LibreHardwareMonitorPackage";
                        }
                        if (Convert.ToString(sensor["SensorType"]) == "Power" && reading >= 0 && reading <= 500)
                            value.Power = reading;
                    }
                }
            }
        }
        catch (ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Runtime.InteropServices.COMException) { }
        return value;
    }

    private static ManagementObjectSearcher Search(string scope, string text)
    {
        return new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(text),
            new EnumerationOptions { ReturnImmediately = true, Rewindable = false, Timeout = TimeSpan.FromSeconds(1) });
    }

    public void Dispose() { timer.Dispose(); }
}

sealed class GpuReading
{
    public long Qpc;
    public string Name, Driver, State, ClockReasons;
    public double? Load, ControllerLoad, Vram, TotalVram, Temp, VramTemp, Graphics, Memory,
        Power, PowerLimit, Fan;
    public bool? ThermalCap, PowerCap;

    public static GpuReading ParseNvidia(string line, long qpc, bool basic = false)
    {
        string[] fields = line.Split(',').Select(field => field.Trim()).ToArray();
        if (basic)
        {
            if (fields.Length != 8) return null;
            var reading = new GpuReading {
                Qpc = qpc, Name = fields[0], Driver = fields[1], Load = Sample.Parse(fields[2]),
                Vram = Sample.Parse(fields[3]), TotalVram = Sample.Parse(fields[4]),
                Temp = Sample.Parse(fields[5]), Graphics = Sample.Parse(fields[6]), Power = Sample.Parse(fields[7]),
                State = "", ClockReasons = ""
            };
            return reading.HasMeasurements ? reading : null;
        }
        if (fields.Length != 17) return null;
        var value = new GpuReading { Qpc = qpc, Name = fields[0], Driver = fields[1], Load = Sample.Parse(fields[2]),
            ControllerLoad = Sample.Parse(fields[3]), Vram = Sample.Parse(fields[4]), TotalVram = Sample.Parse(fields[5]),
            Temp = Sample.Parse(fields[6]), VramTemp = Sample.Parse(fields[7]), Graphics = Sample.Parse(fields[8]),
            Memory = Sample.Parse(fields[9]), Power = Sample.Parse(fields[10]), PowerLimit = Sample.Parse(fields[11]),
            State = fields[12].StartsWith("P", StringComparison.Ordinal) ? fields[12] : "",
            ClockReasons = fields[13].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? fields[13] : "",
            Fan = Sample.Parse(fields[16]) };
        value.ThermalCap = Flag(fields[14], 0x60, value.ClockReasons);
        value.PowerCap = Flag(fields[15], 0x84, value.ClockReasons);
        return value.HasMeasurements ? value : null;
    }

    private bool HasMeasurements
    {
        get { return Load.HasValue || Temp.HasValue || Vram.HasValue || Graphics.HasValue || Power.HasValue; }
    }

    private static bool? Flag(string field, uint mask, string hex)
    {
        if (field == "Active") return true;
        ulong value;
        if (hex.Length > 2 && ulong.TryParse(hex.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
            return (value & mask) != 0;
        return field == "Not Active" ? (bool?)false : null;
    }

    public void CopyTo(Sample sample)
    {
        sample.Gpu = Load; sample.Vram = Vram; sample.TotalVram = TotalVram;
        sample.GpuTemp = Temp; sample.GpuClock = Graphics; sample.GpuPower = Power;
        sample.GpuController = ControllerLoad; sample.VramTemp = VramTemp; sample.GpuMemoryClock = Memory;
        sample.GpuPowerLimit = PowerLimit; sample.GpuState = State; sample.GpuClockReasons = ClockReasons;
        sample.GpuFan = Fan; sample.GpuThermalCap = ThermalCap; sample.GpuPowerCap = PowerCap;
    }
}

sealed class NvidiaCapture : IDisposable
{
    private enum AttemptEnd { Stopped, Exited, TimedOut, Failed }
    private enum RetryAction { Retry, UseBasic, GiveUp }
    private const int FirstReadingTimeoutSeconds = 18;
    private const int ReadingGapTimeoutSeconds = 8;
    private const int InitialTimeoutsBeforeFallback = 2;
    private const int InitialFailureLimit = 6;
    private const int SelectedIndex = 0;
    private const int InventoryTimeoutMs = 12000;
    private const string InventoryArguments = "--query-gpu=index,name,pci.bus_id --format=csv,noheader,nounits";
    private const string ExtendedFields = "name,driver_version,utilization.gpu,utilization.memory,memory.used,memory.total"
        + ",temperature.gpu,temperature.memory,clocks.gr,clocks.mem,power.draw,power.limit,pstate"
        + ",clocks_event_reasons.active,clocks_event_reasons.sw_thermal_slowdown,clocks_event_reasons.sw_power_cap,fan.speed";
    private const string BasicFields = "name,driver_version,utilization.gpu,memory.used,memory.total,temperature.gpu,clocks.gr,power.draw";
    private readonly ManualResetEvent stop = new ManualResetEvent(false);
    private readonly Thread worker;
    private readonly Task<string> inventory;
    private volatile GpuReading last;
    private volatile string status = "GPU 采集初始化";
    private volatile string extendedError, basicError;
    private int pid;

    public GpuReading Last { get { return last; } }
    public string Status { get { return status; } }
    public int Pid { get { return Volatile.Read(ref pid); } }
    public string Inventory
    {
        get { return inventory == null ? "未找到 nvidia-smi" : inventory.IsCompleted ? inventory.Result : "枚举中"; }
    }
    public string UsedIndex
    {
        get
        {
            string index = SelectedIndex.ToString(CultureInfo.InvariantCulture);
            return last == null ? "未取得读数（请求索引 " + index + "）" : index;
        }
    }
    public string Diagnostic
    {
        get
        {
            if (worker == null) return status + " · 未找到 nvidia-smi";
            string extended = extendedError;
            string basic = basicError;
            return status + (extended == null ? "" : " · 扩展模式曾发生：" + extended)
                + (basic == null ? "" : " · 基础模式曾发生：" + basic);
        }
    }

    public NvidiaCapture(string path)
    {
        if (path == null)
        {
            status = "GPU 采集不可用";
            return;
        }
        worker = new Thread(() => Run(path)) { IsBackground = true, Name = "NVIDIA telemetry" };
        worker.Start();
        inventory = Task.Run(() => ReadInventory(stop, accept => Feed.Start(path, InventoryArguments, accept), InventoryTimeoutMs));
    }

    private void Run(string path)
    {
        var policy = new RetryPolicy();
        int retryMs = 1000;
        while (!stop.WaitOne(0))
        {
            GpuReading before = last;
            bool basic = policy.Basic;
            string error;
            AttemptEnd end = Collect(path, basic, out error);
            if (end == AttemptEnd.Stopped || stop.WaitOne(0)) return;
            bool received = !ReferenceEquals(last, before);
            if (basic) basicError = error;
            else extendedError = error;
            RetryAction action = policy.AfterAttempt(end, received);
            if (action == RetryAction.GiveUp)
            {
                status = "GPU 采集不可用";
                return;
            }
            if (action == RetryAction.UseBasic)
            {
                status = "GPU 切换基础模式";
                retryMs = 1000;
                continue;
            }

            status = received || end == AttemptEnd.TimedOut ? "GPU 正在重试" : "GPU 采集不可用";
            if (received) retryMs = 1000;
            if (stop.WaitOne(retryMs)) return;
            retryMs = Math.Min(retryMs * 2, 10000);
        }
    }

    private sealed class RetryPolicy
    {
        private bool hasReadings;
        private int failures, consecutiveInitialTimeouts;
        public bool Basic { get; private set; }

        public RetryAction AfterAttempt(AttemptEnd end, bool received)
        {
            hasReadings |= received;
            if (hasReadings) return RetryAction.Retry;
            if (++failures >= InitialFailureLimit) return RetryAction.GiveUp;
            if (Basic) return RetryAction.Retry;

            consecutiveInitialTimeouts = end == AttemptEnd.TimedOut ? consecutiveInitialTimeouts + 1 : 0;
            if (end != AttemptEnd.Exited && consecutiveInitialTimeouts < InitialTimeoutsBeforeFallback)
                return RetryAction.Retry;
            Basic = true;
            return RetryAction.UseBasic;
        }
    }

    internal static void TestRetryPolicy()
    {
        var cold = new RetryPolicy();
        if (cold.AfterAttempt(AttemptEnd.TimedOut, false) != RetryAction.Retry
            || cold.AfterAttempt(AttemptEnd.TimedOut, false) != RetryAction.UseBasic || !cold.Basic)
            throw new InvalidOperationException("NVIDIA cold timeouts did not select basic mode");
        for (int i = 0; i < InitialFailureLimit - 3; i++)
            if (cold.AfterAttempt(AttemptEnd.Failed, false) != RetryAction.Retry)
                throw new InvalidOperationException("NVIDIA initial retries ended early");
        if (cold.AfterAttempt(AttemptEnd.Exited, false) != RetryAction.GiveUp)
            throw new InvalidOperationException("NVIDIA initial retry limit did not take effect");

        var warm = new RetryPolicy();
        warm.AfterAttempt(AttemptEnd.TimedOut, true);
        for (int i = 0; i <= InitialFailureLimit; i++)
            if (warm.AfterAttempt(AttemptEnd.Exited, false) != RetryAction.Retry || warm.Basic)
                throw new InvalidOperationException("NVIDIA proven mode must keep retrying without fallback");

        var intermittent = new RetryPolicy();
        intermittent.AfterAttempt(AttemptEnd.TimedOut, false);
        intermittent.AfterAttempt(AttemptEnd.Failed, false);
        if (intermittent.AfterAttempt(AttemptEnd.TimedOut, false) != RetryAction.Retry
            || intermittent.AfterAttempt(AttemptEnd.Exited, false) != RetryAction.UseBasic)
            throw new InvalidOperationException("NVIDIA timeout streak or early exit detection failed");
    }

    private AttemptEnd Collect(string path, bool basic, out string error)
    {
        long start = Stopwatch.GetTimestamp();
        GpuReading before = last;
        error = null;
        try
        {
            using (Feed feed = Feed.Start(path, "-i " + SelectedIndex.ToString(CultureInfo.InvariantCulture) + " --query-gpu=" + (basic ? BasicFields : ExtendedFields)
                + " --format=csv,noheader,nounits -l 1", line => AcceptReading(line, basic)))
            {
                Volatile.Write(ref pid, feed.Process.Id);
                while (!stop.WaitOne(250))
                {
                    if (feed.Process.HasExited)
                    {
                        error = "nvidia-smi 退出码 " + feed.Process.ExitCode;
                        return AttemptEnd.Exited;
                    }
                    GpuReading reading = last;
                    bool received = reading != null && !ReferenceEquals(reading, before);
                    long updated = received ? reading.Qpc : start;
                    int timeout = received ? ReadingGapTimeoutSeconds : FirstReadingTimeoutSeconds;
                    if (Stopwatch.GetTimestamp() - updated >= timeout * Stopwatch.Frequency)
                    {
                        error = received ? "nvidia-smi 读数中断" : "nvidia-smi 首次读数超时";
                        return AttemptEnd.TimedOut;
                    }
                }
                return AttemptEnd.Stopped;
            }
        }
        catch (Exception failure)
        {
            error = "nvidia-smi " + failure.GetType().Name;
            return AttemptEnd.Failed;
        }
    }

    private void AcceptReading(string line, bool basic)
    {
        try
        {
            GpuReading reading = GpuReading.ParseNvidia(line, Stopwatch.GetTimestamp(), basic);
            if (reading == null) return;
            last = reading;
            status = basic ? "GPU 基础模式" : "GPU 采集中";
        }
        catch (Exception) { /* A failed reading is handled by the timeout. */ }
    }

    public void Dispose()
    {
        stop.Set();
        if (worker != null) worker.Join();
        if (inventory != null) inventory.GetAwaiter().GetResult();
        stop.Dispose();
    }

    private static string ReadInventory(WaitHandle stopSignal, Func<Action<string>, Feed> start, int timeoutMs)
    {
        var devices = new System.Collections.Generic.SortedDictionary<int, string>();
        var clock = Stopwatch.StartNew();
        string result = "成功";
        try
        {
            using (Feed feed = start(line => {
                int index;
                string item;
                if (TryReadDevice(line, out index, out item))
                    lock (devices) devices[index] = item;
            }))
            {
                while (!feed.Process.HasExited)
                {
                    long remaining = timeoutMs - clock.ElapsedMilliseconds;
                    if (remaining <= 0) { result = "超时"; break; }
                    if (stopSignal.WaitOne((int)Math.Min(remaining, 100))) { result = "录制已停止"; break; }
                }
                if (result == "成功" && feed.Process.ExitCode != 0)
                    result = "nvidia-smi 退出码 " + feed.Process.ExitCode;
            }
        }
        catch (Exception error) { result = error.GetType().Name; }
        lock (devices)
        {
            if (devices.Count == 0) return result == "成功" ? "未返回设备" : result;
            string lines = string.Join(" | ", devices.Values);
            return result == "成功" ? lines : result + "（部分结果）：" + lines;
        }
    }

    private static bool TryReadDevice(string line, out int index, out string item)
    {
        index = -1;
        item = null;
        int first = line.IndexOf(','), last = line.LastIndexOf(',');
        if (first <= 0 || last <= first || !int.TryParse(line.Substring(0, first).Trim(), NumberStyles.None,
            CultureInfo.InvariantCulture, out index) || index < 0) return false;
        string name = line.Substring(first + 1, last - first - 1).Trim();
        string bus = line.Substring(last + 1).Trim();
        if (name.Length == 0 || bus.Length == 0) return false;
        if (name.Length >= 2 && name[0] == '"' && name[name.Length - 1] == '"')
            name = name.Substring(1, name.Length - 2).Replace("\"\"", "\"");
        item = "索引 " + index.ToString(CultureInfo.InvariantCulture) + " · " + name + " · PCI " + bus;
        return true;
    }

    internal static void TestInventory(string testExecutable)
    {
        int index;
        string item;
        if (!TryReadDevice("2, \"Example, GPU\", 00000000:03:00.0", out index, out item) || index != 2
            || item != "索引 2 · Example, GPU · PCI 00000000:03:00.0"
            || TryReadDevice("unsupported option", out index, out item))
            throw new InvalidOperationException("NVIDIA inventory row parsing failed");
        using (var stopSignal = new ManualResetEvent(false))
        {
            string result = ReadInventory(stopSignal, accept => Feed.Start(testExecutable, "--self-test-job-child", accept), 150);
            if (result != "超时") throw new InvalidOperationException("NVIDIA one-shot inventory did not time out");
        }
    }
}
