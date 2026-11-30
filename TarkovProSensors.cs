using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Threading;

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

    public static GpuReading ParseNvidia(string line, long qpc)
    {
        string[] fields = line.Split(',').Select(field => field.Trim()).ToArray();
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
        return value.Load.HasValue || value.Temp.HasValue ? value : null;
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
