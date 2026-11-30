using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

static class TarkovDiagnostics
{
    public const string FileName = "diagnostics.txt";
    private const string Game = "EscapeFromTarkov.exe";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private sealed class Evidence
    {
        public DateTimeOffset Time;
        public string Text;
        public string Fingerprint;
    }

    private sealed class Hitch
    {
        public DateTimeOffset Start, End;
        public double Ms;
    }

    private sealed class Frames
    {
        public int Count, Over100;
        public readonly List<Hitch> Worst = new List<Hitch>();
    }

    private sealed class FrameSummary
    {
        public int Pid;
        public Frames Main;
    }

    public static void Write(string folder, string output)
    {
        var header = File.ReadLines(Path.Combine(folder, "report.txt")).ToArray();
        if (Header(header, "状态") != "已停止") throw new InvalidOperationException("请先结束录制，再生成诊断。");
        DateTimeOffset start = DateTimeOffset.Parse(Header(header, "开始"), Invariant);
        double duration = double.Parse(Header(header, "记录时长（秒）"), Invariant);
        DateTimeOffset end = start.AddSeconds(duration);
        var timeline = new List<Evidence>();
        var availability = new List<string>();
        var lines = new List<string> { "塔科夫崩溃与卡顿诊断", "会话 " + start.ToString("o") + " 至 " + end.ToString("o") };
        FrameSummary frames = null;
        Attempt("帧时间与硬件采样", availability, () => {
            frames = ReadFrames(folder);
            AppendHitches(folder, frames, lines);
            return frames.Main == null ? "未录到帧" : "已读取";
        });
        bool crash = false;
        Attempt("Windows 应用程序日志", availability, () => {
            crash = ReadWindows("Application", "EventID=1000 or EventID=1001 or EventID=1002", start,
                end.AddSeconds(60), frames == null ? 0 : frames.Pid, timeline);
            return "已查询（包含停止后 60 秒）";
        });
        Attempt("Windows GPU 内核故障报告", availability, () => {
            ReadGpuKernelReports(start, end.AddSeconds(90), timeline);
            return "已查询（包含停止后 90 秒）";
        });
        Attempt("Windows 系统日志", availability, () => {
            ReadWindows("System", "EventID=153 or EventID=4101 or EventID=13 or EventID=14 or EventID=17 or EventID=18 or EventID=19 or EventID=129 or EventID=2004",
                start, end.AddSeconds(15), 0, timeline);
            return "已查询";
        });
        Attempt("游戏阶段日志", availability, () => ReadGameStages(start, end, timeline));
        bool removed = false, removalReason = false;
        Attempt("Unity 崩溃文件", availability, () => ReadCrash(start, end, timeline, out removed, out removalReason));

        lines.Add("");
        lines.Add("证据时间线");
        foreach (Evidence entry in timeline.OrderBy(item => item.Time)
            .GroupBy(item => new { item.Time, item.Text }).Select(group => group.First()))
            lines.Add(entry.Time.ToString("MM-dd HH:mm:ss.fff zzz") + "  " + entry.Text);
        if (timeline.Count == 0) lines.Add("查询窗口内未找到匹配证据。");
        if (crash) Attempt("近 7 天相似崩溃", availability, () => AppendHistory(start, timeline, lines));
        lines.Add("");
        if (removed && crash)
            lines.Add("判读：Unity 记录 D3D11 设备丢失，Windows 记录塔科夫崩溃。按上述时间核对先后关系。");
        else if (crash)
            lines.Add("判读：Windows 记录塔科夫崩溃，触发原因需结合游戏日志和转储。");
        else
            lines.Add("判读：此窗口未匹配到 Windows 上的塔科夫崩溃事件。长帧本身只反映出帧间隔。");
        if (removed && !removalReason)
            lines.Add("仍缺证据：日志未提供 GetDeviceRemovedReason 的具体结果，设备为何丢失尚无法确认。");
        if (crash)
            lines.Add("转储字段可确认异常操作和地址，调用栈归因仍需对应构建符号。");
        lines.Add("GPU、内存和磁盘是秒级采样。窗口内的并发变化仅提供时间关联。");
        lines.Add("");
        lines.Add("数据来源与覆盖");
        lines.AddRange(availability);

        string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temp, lines, new UTF8Encoding(true));
            if (File.Exists(output)) File.Replace(temp, output, null);
            else File.Move(temp, output);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string Header(IEnumerable<string> lines, string key)
    {
        string prefix = key + "  ";
        return lines.First(line => line.StartsWith(prefix, StringComparison.Ordinal)).Substring(prefix.Length);
    }

    private static void Attempt(string source, List<string> coverage, Func<string> read)
    {
        try { coverage.Add(source + "  " + read()); }
        catch (Exception error) { coverage.Add(source + "  读取失败（" + error.GetType().Name + "）"); }
    }

    // Recorder frame and hardware files have fixed numeric/timestamp columns.
    private static FrameSummary ReadFrames(string folder)
    {
        var chains = new Dictionary<Tuple<int, string>, Frames>();
        foreach (string row in File.ReadLines(Path.Combine(folder, "frames.csv")).Skip(1))
        {
            string[] data = row.Split(',');
            DateTimeOffset time;
            int pid;
            double ms;
            if (data.Length < 5 || !int.TryParse(data[2], out pid) ||
                !DateTimeOffset.TryParse(data[0], Invariant, DateTimeStyles.None, out time) ||
                !double.TryParse(data[4], NumberStyles.Float, Invariant, out ms) || !(ms > 0) || double.IsInfinity(ms)) continue;
            var key = Tuple.Create(pid, data[3]);
            Frames chain;
            if (!chains.TryGetValue(key, out chain)) chains.Add(key, chain = new Frames());
            chain.Count++;
            if (ms < 100) continue;
            chain.Over100++;
            if (chain.Worst.Count == 5 && ms <= chain.Worst[4].Ms) continue;
            chain.Worst.Add(new Hitch { Start = time.AddMilliseconds(-ms), End = time, Ms = ms });
            chain.Worst.Sort((left, right) => right.Ms.CompareTo(left.Ms));
            if (chain.Worst.Count > 5) chain.Worst.RemoveAt(5);
        }
        var main = chains.OrderByDescending(pair => pair.Value.Count).FirstOrDefault();
        return main.Key == null ? new FrameSummary() : new FrameSummary { Pid = main.Key.Item1, Main = main.Value };
    }

    private static void AppendHitches(string folder, FrameSummary frames, List<string> lines)
    {
        if (frames.Main == null) return;
        lines.Add("主要交换链 PID " + frames.Pid + "，共 " + frames.Main.Count + " 帧，"
            + frames.Main.Over100 + " 个间隔达到 100 ms");
        using (var file = File.ReadLines(Path.Combine(folder, "seconds.csv")).GetEnumerator())
        {
            if (!file.MoveNext()) return;
            string[] fields = file.Current.Split(',');
            var samples = new List<Tuple<DateTimeOffset, string[]>>();
            while (file.MoveNext())
            {
                string[] data = file.Current.Split(',');
                DateTimeOffset time;
                if (data.Length == fields.Length && DateTimeOffset.TryParse(data[0], Invariant, DateTimeStyles.None, out time))
                    samples.Add(Tuple.Create(time, data));
            }
            foreach (Hitch hitch in frames.Main.Worst)
            {
                var window = samples.Where(sample => sample.Item1 >= hitch.Start.AddSeconds(-1)
                    && sample.Item1 <= hitch.End.AddSeconds(1)).Select(sample => sample.Item2).ToArray();
                lines.Add("长帧 " + hitch.Start.ToString("MM-dd HH:mm:ss.fff") + " → " + hitch.End.ToString("MM-dd HH:mm:ss.fff")
                    + "  " + hitch.Ms.ToString("0.0", Invariant) + " ms（" + window.Length + " 个硬件采样）");
                lines.Add("  GPU 利用率 " + Range(window, fields, "gpu_pct", "%") + "，CPU 温度 "
                    + Range(window, fields, "cpu_temp_c", "°C") + "，可用内存 " + Range(window, fields, "ram_available_mib", " MiB")
                    + "，磁盘平均传输延迟 " + Range(window, fields, "disk_avg_transfer_ms", " ms"));
            }
        }
    }

    private static string Range(string[][] samples, string[] header, string field, string unit)
    {
        int index = Array.IndexOf(header, field);
        if (index < 0) return "缺失";
        var values = new List<double>();
        foreach (string[] sample in samples)
        {
            double number;
            if (double.TryParse(sample[index], NumberStyles.Float, Invariant, out number)) values.Add(number);
        }
        return values.Count == 0 ? "缺失" : values.Min().ToString("0.#", Invariant) + "–" + values.Max().ToString("0.#", Invariant) + unit;
    }

    private static bool ReadWindows(string channel, string ids, DateTimeOffset start, DateTimeOffset end, int pid, List<Evidence> timeline)
    {
        string format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        string query = "*[System[(" + ids + ") and TimeCreated[@SystemTime >= '" + start.UtcDateTime.ToString(format, Invariant)
            + "' and @SystemTime <= '" + end.UtcDateTime.ToString(format, Invariant) + "']]]";
        bool crashed = false;
        using (var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query)))
        {
            EventRecord record;
            while ((record = reader.ReadEvent()) != null)
            using (record)
            {
                if (!record.TimeCreated.HasValue) continue;
                string provider = record.ProviderName ?? "";
                var evidence = new Evidence { Time = new DateTimeOffset(record.TimeCreated.Value), Text = provider + " 事件 " + record.Id };
                if (channel == "System")
                {
                    if (!Regex.IsMatch(provider, @"^(nvlddmkm|Display|disk|stornvme|storahci|Microsoft-Windows-(WHEA-Logger|Resource-Exhaustion-Detector))$", RegexOptions.IgnoreCase))
                        continue;
                    if (provider.Equals("nvlddmkm", StringComparison.OrdinalIgnoreCase))
                        foreach (EventProperty field in record.Properties)
                        {
                            string value = field.Value as string;
                            if (value != null && Regex.IsMatch(value, @"^(?:\\Device\\Video\d+|Error occurred on GPUID: \d+)$"))
                                evidence.Text += " " + value;
                        }
                }
                else
                {
                    XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
                    var data = XElement.Parse(record.ToXml()).Descendants(ns + "Data").ToList();
                    if (!data.Any(value => string.Equals(value.Value, Game, StringComparison.OrdinalIgnoreCase))) continue;
                    string id = Value(data, "ProcessId");
                    int process;
                    if (pid != 0 && TryPid(id, out process) && process != pid) continue;
                    string type = Value(data, "EventName");
                    if (record.Id == 1001 && type != "APPCRASH" && type != "BEX64" && !type.StartsWith("AppHang", StringComparison.Ordinal))
                        continue;
                    string module = Value(data, record.Id == 1000 ? "ModuleName" : "P4");
                    string code = Value(data, record.Id == 1000 ? "ExceptionCode" : "P7");
                    string offset = Value(data, record.Id == 1000 ? "FaultingOffset" : "P8");
                    if (record.Id == 1000 || type == "APPCRASH" || type == "BEX64") crashed = true;
                    evidence.Text += " " + Game + " " + type;
                    if (Regex.IsMatch(module, @"^[a-zA-Z0-9_.-]+.dll$")) evidence.Text += " 模块 " + module;
                    if (Regex.IsMatch(code, @"^(?:0x)?[0-9a-fA-F]{8}$")) evidence.Text += " 异常 " + code;
                    if (Regex.IsMatch(offset, @"^(?:0x)?[0-9a-fA-F]{8,16}$")) evidence.Text += " 偏移 " + offset;
                    if (record.Id == 1000)
                    {
                        string version = Value(data, "ModuleVersion");
                        if (Regex.IsMatch(version, @"^[0-9.]+$")) evidence.Text += " 模块版本 " + version;
                        if (module.Length != 0 && version.Length != 0 && code.Length != 0 && offset.Length != 0)
                            evidence.Fingerprint = string.Join("|", module, version, code, offset).ToLowerInvariant();
                    }
                    if (id.Length == 0 && record.Id == 1001) evidence.Text += "（按应用名和时间匹配）";
                }
                timeline.Add(evidence);
            }
        }
        return crashed;
    }

    private static string AppendHistory(DateTimeOffset start, List<Evidence> current, List<string> lines)
    {
        var history = new List<Evidence>();
        ReadWindows("Application", "EventID=1000", start.AddDays(-7), start.AddTicks(-1), 0, history);
        var signatures = new HashSet<string>(current.Where(item => item.Fingerprint != null).Select(item => item.Fingerprint));
        var recent = history.OrderByDescending(item => item.Time).Take(8).ToArray();
        if (recent.Length == 0) return "未发现更早的塔科夫 Application Error";
        lines.Add("");
        lines.Add("近 7 天的塔科夫崩溃对照（最多列 8 次）");
        foreach (Evidence entry in recent)
        {
            lines.Add(entry.Time.ToString("MM-dd HH:mm:ss.fff zzz") + "  " + entry.Text
                + (entry.Fingerprint != null && signatures.Contains(entry.Fingerprint) ? "（与本次崩溃签名相同）" : ""));
            var driverEvents = new List<Evidence>();
            ReadWindows("System", "EventID=153 or EventID=4101", entry.Time.AddSeconds(-15), entry.Time, 0, driverEvents);
            foreach (Evidence driver in driverEvents.Where(item => item.Text.StartsWith("nvlddmkm", StringComparison.OrdinalIgnoreCase)
                || item.Text.StartsWith("Display", StringComparison.OrdinalIgnoreCase)).Take(4))
                lines.Add("  " + driver.Time.ToString("MM-dd HH:mm:ss.fff zzz") + "  " + driver.Text
                    + "，早于崩溃 " + (entry.Time - driver.Time).TotalSeconds.ToString("0.0", Invariant) + " 秒");
        }
        return "已查询并对齐先前的驱动事件";
    }

    private static void ReadGpuKernelReports(DateTimeOffset start, DateTimeOffset end, List<Evidence> timeline)
    {
        const string format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        string query = "*[System[EventID=1001 and TimeCreated[@SystemTime >= '" + start.UtcDateTime.ToString(format, Invariant)
            + "' and @SystemTime <= '" + end.UtcDateTime.ToString(format, Invariant) + "']] and EventData[Data='LiveKernelEvent']]";
        using (var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query)))
        {
            EventRecord record;
            while ((record = reader.ReadEvent()) != null)
            using (record)
            {
                if (!record.TimeCreated.HasValue) continue;
                XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
                string code = Value(XElement.Parse(record.ToXml()).Descendants(ns + "Data"), "P1");
                if (code == "117" || code == "141" || code == "142")
                    timeline.Add(new Evidence { Time = new DateTimeOffset(record.TimeCreated.Value),
                        Text = "Windows Error Reporting 事件 1001 LiveKernelEvent " + code + "（系统级，按时间匹配）" });
            }
        }
    }

    private static bool TryPid(string value, out int pid)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(value.Substring(2), NumberStyles.HexNumber, Invariant, out pid);
        return int.TryParse(value, out pid);
    }

    private static string Value(IEnumerable<XElement> data, string name)
    {
        XElement entry = data.FirstOrDefault(node => (string)node.Attribute("Name") == name);
        return entry == null ? "" : entry.Value;
    }

    private static string ReadGameStages(DateTimeOffset start, DateTimeOffset end, List<Evidence> timeline)
    {
        string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", "") as string;
        if (string.IsNullOrEmpty(steam)) return "未找到 Steam 路径";
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(steam) };
        string config = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(config))
            foreach (string line in File.ReadLines(config))
            {
                Match path = Regex.Match(line, @"^\s*""path""\s+""([^""]+)""");
                if (path.Success) libraries.Add(Path.GetFullPath(path.Groups[1].Value.Replace(@"\\", @"\")));
            }
        int found = 0;
        foreach (string library in libraries)
        {
            string root = Path.Combine(library, "steamapps", "common", "Escape from Tarkov", "build", "Logs");
            if (!Directory.Exists(root)) continue;
            foreach (string session in Directory.EnumerateDirectories(root, "log_*"))
            {
                string name = Path.GetFileName(session);
                DateTime launched;
                if (name.Length < 23 || !DateTime.TryParseExact(name.Substring(4, 19), "yyyy.MM.dd_HH-mm-ss", Invariant,
                    DateTimeStyles.AssumeLocal, out launched) || new DateTimeOffset(launched) < start.AddSeconds(-90)
                    || new DateTimeOffset(launched) > end) continue;
                foreach (string file in Directory.EnumerateFiles(session, "*application_*.log"))
                {
                    found++;
                    foreach (string row in File.ReadLines(file))
                    {
                        Match stage = Regex.Match(row, @"^(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+)\|[^|]*\|[^|]*\|application\|(?<phase>MatchingCompleted|LocationLoaded|GameStarting|GameStarted)\b");
                        DateTimeOffset time;
                        if (stage.Success && DateTimeOffset.TryParse(stage.Groups["time"].Value, Invariant, DateTimeStyles.AssumeLocal, out time)
                            && time >= start && time <= end)
                            timeline.Add(new Evidence { Time = time, Text = "游戏 " + stage.Groups["phase"].Value });
                    }
                }
            }
        }
        return found == 0 ? "会话窗口内未找到 Steam 版 application 日志" : "已读取 " + found + " 个 application 日志";
    }

    private static string ReadCrash(DateTimeOffset start, DateTimeOffset end, List<Evidence> timeline, out bool removed, out bool reason)
    {
        removed = reason = false;
        string root = Path.Combine(Path.GetTempPath(), "Battlestate Games", "EscapeFromTarkov", "Crashes");
        if (!Directory.Exists(root)) return "目录不存在";
        int found = 0;
        foreach (string folder in Directory.EnumerateDirectories(root, "Crash_*"))
        {
            DateTimeOffset time;
            if (!DateTimeOffset.TryParseExact(Path.GetFileName(folder), "'Crash_'yyyy-MM-dd_HHmmssfff", Invariant,
                DateTimeStyles.AssumeUniversal, out time) || time < start || time > end.AddSeconds(15)) continue;
            time = time.ToOffset(start.Offset);
            found++;
            string player = Path.Combine(folder, "Player.log");
            if (File.Exists(player))
            using (var stream = File.Open(player, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Position = Math.Max(0, stream.Length - 4 * 1024 * 1024);
                using (var reader = new StreamReader(stream))
                {
                    var codes = new HashSet<string>();
                    bool deviceRemovedInLog = false, lockAfterRemoval = false;
                    string row;
                    while ((row = reader.ReadLine()) != null)
                    {
                        bool hasReason = row.IndexOf("GetDeviceRemovedReason", StringComparison.OrdinalIgnoreCase) >= 0;
                        foreach (Match code in Regex.Matches(row, @"\b0x887A[0-9A-F]{4}\b", RegexOptions.IgnoreCase))
                        {
                            string id = code.Value.ToUpperInvariant();
                            if (id == "0X887A0005") { removed = true; deviceRemovedInLog = true; }
                            if (hasReason && id != "0X887A0005") reason = true;
                            codes.Add((hasReason ? "GetDeviceRemovedReason " : "DXGI ") + id);
                        }
                        if (deviceRemovedInLog && row.IndexOf("attempt to lock null buffer", StringComparison.OrdinalIgnoreCase) >= 0)
                            lockAfterRemoval = true;
                    }
                    if (codes.Count > 0) timeline.Add(new Evidence { Time = time, Text = "Unity 崩溃包 Player.log " + string.Join("，", codes.OrderBy(code => code)) + "（包时间）" });
                    if (lockAfterRemoval) timeline.Add(new Evidence { Time = time, Text = "Unity Player.log 在设备丢失错误后记录访问空缓冲区" });
                }
            }
            string dump = Path.Combine(folder, "crash.dmp");
            if (File.Exists(dump)) timeline.Add(new Evidence { Time = time, Text = "Unity crash.dmp " + DumpException(dump) });
        }
        return found == 0 ? "本会话窗口内无匹配崩溃包" : "已匹配 " + found + " 个崩溃包（检查 Player.log 末尾 4 MiB）";
    }

    private static string DumpException(string path)
    {
        using (var reader = new BinaryReader(File.OpenRead(path)))
        {
            var stream = reader.BaseStream;
            if (stream.Length < 32 || reader.ReadUInt32() != 0x504D444D) return "转储头不可读";
            reader.ReadUInt32();
            uint count = reader.ReadUInt32(), directory = reader.ReadUInt32();
            if (count > 4096 || directory + 12L * count > stream.Length) return "转储目录不可读";
            stream.Position = directory;
            for (int i = 0; i < count; i++)
            {
                uint type = reader.ReadUInt32(), size = reader.ReadUInt32(), offset = reader.ReadUInt32();
                if (type != 6 || size < 56 || offset + 56L > stream.Length) continue;
                stream.Position = offset + 8L;
                uint code = reader.ReadUInt32();
                stream.Position = offset + 24L;
                ulong address = reader.ReadUInt64();
                uint parameters = reader.ReadUInt32();
                string text = string.Format(Invariant, "异常 0x{0:X8}，指令地址 0x{1:X}", code, address);
                if (code != 0xc0000005 || parameters < 2) return text;
                stream.Position = offset + 40L;
                ulong operation = reader.ReadUInt64(), target = reader.ReadUInt64();
                return text + string.Format(Invariant, "，访问类型 {0}，目标地址 0x{1:X}", operation == 0 ? "读取" :
                    operation == 1 ? "写入" : operation == 8 ? "执行" : operation.ToString(Invariant), target);
            }
            return "未找到异常流";
        }
    }
}
