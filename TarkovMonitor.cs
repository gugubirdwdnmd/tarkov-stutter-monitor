using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;

static class Style
{
    public static readonly Color Background = Color.FromArgb(15, 19, 19);
    public static readonly Color Surface = Color.FromArgb(26, 34, 32);
    public static readonly Color Grid = Color.FromArgb(58, 74, 69);
    public static readonly Color Text = Color.FromArgb(234, 241, 234);
    public static readonly Color Light = Color.FromArgb(170, 193, 180);
    public static readonly Color Green = Color.FromArgb(179, 231, 156);
    public static readonly Color Amber = Color.FromArgb(254, 195, 115);
    public static readonly Color Blue = Color.FromArgb(131, 208, 237);

    public static Font Font(float size, bool bold = false)
    { return new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular); }

    public static Label Label(string text, float size, Color color, bool bold = false)
    { return new Label { Text = text, AutoSize = true, Font = Font(size, bold), ForeColor = color, Margin = new Padding(0) }; }

    public static Button Button(string text, int width, bool primary = false)
    {
        var button = new Button { Text = text, Width = width, Height = 40, Font = Font(10, primary),
            FlatStyle = FlatStyle.Flat, ForeColor = primary ? Background : Text,
            BackColor = primary ? Green : Surface, UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 8, 0) };
        button.FlatAppearance.BorderColor = primary ? Green : Grid;
        return button;
    }
}

sealed class Trend : Control
{
    private readonly bool timing;
    public bool TemperatureMode { get; set; }
    public readonly List<DisplaySample> Values = new List<DisplaySample>();
    public readonly List<double> Markers = new List<double>();
    private readonly Font small = Style.Font(9);
    private readonly Font title = Style.Font(11, true);

    public Trend(bool timing)
    {
        this.timing = timing;
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Style.Surface;
        AccessibleName = timing ? "逐秒帧时间图" : "硬件占用趋势图";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graph = e.Graphics;
        graph.SmoothingMode = SmoothingMode.AntiAlias;
        float unit = graph.DpiX / 96f;
        var area = RectangleF.FromLTRB(49 * unit, 42 * unit, Width - 20 * unit, Height - 27 * unit);
        if (area.Width <= 0 || area.Height <= 0) return;
        Label(graph, timing ? "帧时间  /  毫秒" : TemperatureMode ? "温度  /  °C" : "硬件占用  /  %", title, Style.Text, 14 * unit, 10 * unit);
        string legend = timing ? "提交 P99 · 绿色     显示 P99 · 蓝色     最长帧 · 橙色" :
            TemperatureMode ? "CPU · 绿色     GPU 核心 · 蓝色     显存 · 橙色" :
            "最忙逻辑核 · 绿色     GPU · 蓝色     磁盘 · 橙色";
        SizeF legendSize = graph.MeasureString(legend, small);
        Label(graph, legend, small, Style.Light, Math.Max(150 * unit, Width - 17 * unit - legendSize.Width), 13 * unit);

        double peak = Values.Select(value => value.Worst).DefaultIfEmpty().Max() ?? 0;
        double displayPeak = Values.Select(value => value.DisplayP99).DefaultIfEmpty().Max() ?? 0;
        double limit = timing ? Math.Max(50, Math.Ceiling(Math.Max(peak, displayPeak) / 50) * 50) : TemperatureMode ? 120 : 100;
        for (int index = 0; index <= 4; index++)
        {
            float y = area.Bottom - area.Height * index / 4;
            using (var line = new Pen(Style.Grid)) graph.DrawLine(line, area.Left, y, area.Right, y);
            Label(graph, (limit * index / 4).ToString("0"), small, Style.Light, 8 * unit, y - 8 * unit);
        }
        Label(graph, "最近 90 秒", small, Style.Light, area.Left, area.Bottom + 4 * unit);
        Label(graph, "现在", small, Style.Light, area.Right - 28 * unit, area.Bottom + 4 * unit);
        double end = Values.Count > 0 ? Values.Last().Seconds : 0;
        foreach (double marker in Markers.Where(marker => marker <= end && marker >= end - 90))
        {
            float x = X(area, end, marker);
            using (var pen = new Pen(Style.Amber, unit) { DashStyle = DashStyle.Dash })
                graph.DrawLine(pen, x, area.Top, x, area.Bottom);
        }
        if (timing)
        {
            Series(graph, area, end, limit, sample => sample.Worst, Style.Amber, unit);
            Series(graph, area, end, limit, sample => sample.DisplayP99, Style.Blue, unit);
            Series(graph, area, end, limit, sample => sample.P99, Style.Green, unit);
        }
        else if (TemperatureMode)
        {
            Series(graph, area, end, limit, sample => sample.CpuTemp, Style.Green, unit);
            Series(graph, area, end, limit, sample => sample.GpuTemp, Style.Blue, unit);
            Series(graph, area, end, limit, sample => sample.VramTemp, Style.Amber, unit);
        }
        else
        {
            Series(graph, area, end, limit, sample => sample.Core, Style.Green, unit);
            Series(graph, area, end, limit, sample => sample.Gpu, Style.Blue, unit);
            Series(graph, area, end, limit, sample => sample.Disk, Style.Amber, unit);
        }
    }

    private static float X(RectangleF area, double end, double second)
    { return area.Right - area.Width * (float)((end - second) / 90); }

    private void Series(Graphics graph, RectangleF area, double end, double limit, Func<DisplaySample, double?> get,
        Color color, float unit)
    {
        using (var pen = new Pen(color, 1.6f * unit))
        {
            PointF? previous = null;
            foreach (DisplaySample value in Values)
            {
                if (value.Seconds < end - 90) continue;
                double? reading = get(value);
                if (!reading.HasValue) { previous = null; continue; }
                var point = new PointF(X(area, end, value.Seconds),
                    area.Bottom - area.Height * (float)Math.Min(1, reading.Value / limit));
                if (previous.HasValue) graph.DrawLine(pen, previous.Value, point);
                else graph.DrawEllipse(pen, point.X - unit, point.Y - unit, 2 * unit, 2 * unit);
                previous = point;
            }
        }
    }

    private static void Label(Graphics graphics, string value, Font font, Color color, float x, float y)
    { using (var brush = new SolidBrush(color)) graphics.DrawString(value, font, brush, x, y); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { small.Dispose(); title.Dispose(); }
        base.Dispose(disposing);
    }
}

sealed class MonitorWindow : Form
{
    private static readonly string DefaultRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TarkovMonitor", "Reports");
    private readonly string reportRoot;
    private readonly Func<int> findGame;
    private readonly string gameName;
    private int selectedPid;
    private readonly CheckBox autoTarkov = new CheckBox { Text = "自动录制塔科夫", Dock = DockStyle.Fill };
    private DateTime selectedStart;
    private string activeProgram;
    private readonly Func<string, TextWriter> openFrameWriter;
    private readonly Task startupCleanup;
    private readonly Button start = Style.Button("开始录制", 108, true);
    private readonly Button mark = Style.Button("标记卡顿", 102);
    private readonly Button export = Style.Button("导出报告", 102);
    private readonly Button elevate = Style.Button("管理员模式", 112);
    private readonly Label state = Style.Label("", 10, Style.Light);
    private readonly Label gpuState = Style.Label("", 9, Style.Light);
    private readonly Label footer = Style.Label("", 10, Style.Light);
    private readonly Label reportSize = Style.Label("报告目录大小…", 9, Style.Light);
    private readonly Label activity = Style.Label("", 9, Style.Light);
    private readonly Label[] readings = new Label[10];
    private readonly Label[] details = new Label[10];
    private readonly Trend frames = new Trend(true);
    private readonly Trend hardware = new Trend(false);
    private readonly Timer timer = new Timer { Interval = 1000 };
    private readonly bool admin;
    private readonly GameWatch watch = new GameWatch();
    private readonly CheckBox closeAfterGame = new CheckBox { Text = "退游戏后关闭工具", Checked = true,
        AutoSize = true, ForeColor = Style.Light, Anchor = AnchorStyles.Right, Margin = new Padding(0) };
    private RecordingWorker recording;
    private string latest;
    private bool hotkey;
    private bool saving, closeWhenSaved;
    private bool closingForSystem;
    private Task<RecordingResult> saveTask;
    private Task exportTask;
    private bool readingReportSize, reportSizeDirty;
    private int visibleAutoMarks, visibleManualMarks, visibleSamples;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr handle, int id);

    public MonitorWindow() : this(DefaultRoot, Session.Game, () => Session.FindGame(), false,
        null, Task.Run(() => { TarkovTraceCleanup.Run(); })) { }

    private MonitorWindow(string root, string gameName, Func<int> findGame, bool testMode,
        Func<string, TextWriter> openFrameWriter = null, Task startupCleanup = null)
    {
        reportRoot = root;
        this.gameName = gameName;
        this.findGame = findGame;
        this.openFrameWriter = openFrameWriter;
        this.startupCleanup = startupCleanup;
        admin = testMode || IsAdmin();
        Text = "程序性能诊断台";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new Size(945, 712);
        MinimumSize = new Size(790, 600);
        BackColor = Style.Background;
        ForeColor = Style.Text;
        StartPosition = FormStartPosition.CenterScreen;
        Font = Style.Font(10);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Padding = new Padding(20, 14, 20, 12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 44, 48, 31, 152 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 54));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        Controls.Add(layout);
        layout.Controls.Add(Style.Label(Text, 22, Style.Text, true), 0, 0);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = new Padding(0), WrapContents = false };
        var folder = Style.Button("报告文件夹", 114);
        var graphMode = Style.Button("查看负载曲线", 128);
        hardware.TemperatureMode = true;
        graphMode.Click += (sender, args) => {
            hardware.TemperatureMode = !hardware.TemperatureMode;
            hardware.AccessibleName = hardware.TemperatureMode ? "硬件温度趋势图" : "硬件占用趋势图";
            graphMode.Text = hardware.TemperatureMode ? "查看负载曲线" : "查看温度曲线";
            hardware.Invalidate();
        };
        var select = Style.Button("选择程序", 94);
        select.Click += (sender, args) => SelectProgram();
        buttons.Controls.AddRange(new Control[] { start, select, mark, export, folder, elevate, graphMode });
        layout.Controls.Add(buttons, 0, 1);
        var statusRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = new Padding(0) };
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 144));
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 136));
        state.AutoSize = false;
        state.AutoEllipsis = true;
        state.Dock = DockStyle.Fill;
        state.TextAlign = ContentAlignment.MiddleLeft;
        gpuState.Anchor = AnchorStyles.Left;
        statusRow.Controls.Add(state, 0, 0);
        statusRow.Controls.Add(gpuState, 1, 0);
        statusRow.Controls.Add(closeAfterGame, 2, 0);
        statusRow.Controls.Add(autoTarkov, 3, 0);
        layout.Controls.Add(statusRow, 0, 2);

        const int columns = 5;
        var tileRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = columns, RowCount = 2,
            Margin = new Padding(0, 0, 0, 4) };
        for (int i = 0; i < columns; i++) tileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        for (int i = 0; i < 2; i++) tileRow.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        string[] labels = { "实时 FPS", "1% Low", "P99 帧时间", "GPU 活动时间", "可用内存",
            "CPU 温度", "GPU 核心温度", "GPU 核心频率", "显存占用", "GPU 功耗" };
        for (int i = 0; i < readings.Length; i++)
        {
            var tile = new Panel { Dock = DockStyle.Fill, BackColor = Style.Surface,
                Margin = new Padding(0, 0, i % columns < columns - 1 ? 8 : 0, 6) };
            var caption = Style.Label(labels[i], 9, Style.Light);
            caption.Location = new Point(10, 6);
            readings[i] = Style.Label("—", 17, Style.Text, true);
            readings[i].Location = new Point(10, 20);
            details[i] = Style.Label("", 8.5f, Style.Light);
            details[i].Location = new Point(10, 49);
            tile.Controls.Add(caption);
            tile.Controls.Add(readings[i]);
            tile.Controls.Add(details[i]);
            tileRow.Controls.Add(tile, i % columns, i / columns);
        }
        layout.Controls.Add(tileRow, 0, 3);
        frames.Dock = hardware.Dock = DockStyle.Fill;
        frames.Margin = new Padding(0, 0, 0, 8);
        hardware.Margin = new Padding(0, 0, 0, 4);
        layout.Controls.Add(frames, 0, 4);
        layout.Controls.Add(hardware, 0, 5);
        activity.Anchor = AnchorStyles.Left;
        layout.Controls.Add(activity, 0, 6);
        var footerRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0) };
        footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 174));
        footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        footer.AutoSize = false;
        footer.AutoEllipsis = true;
        footer.Dock = DockStyle.Fill;
        footer.TextAlign = ContentAlignment.MiddleLeft;
        reportSize.Anchor = AnchorStyles.Right;
        footerRow.Controls.Add(footer, 0, 0);
        footerRow.Controls.Add(reportSize, 1, 0);
        var diagnostics = Style.Button("上次报告", 88);
        diagnostics.Dock = DockStyle.Fill;
        diagnostics.Margin = new Padding(4, 0, 0, 0);
        diagnostics.Click += async (sender, args) => {
            if (latest == null || saving || exportTask != null) return;
            string source = latest;
            string output = Path.Combine(source, TarkovDiagnostics.FileName);
            diagnostics.Enabled = false;
            try
            {
                await Task.Run(() => TarkovDiagnostics.Write(source, output));
                if (!IsDisposed)
                    using (var dashboard = new DiagnosisWindow(output)) dashboard.ShowDialog(this);
            }
            catch (Exception error) { if (!IsDisposed) ShowProblem(error); }
            finally { if (!IsDisposed) diagnostics.Enabled = true; }
        };
        footerRow.Controls.Add(diagnostics, 2, 0);
        layout.Controls.Add(footerRow, 0, 7);

        start.Click += (sender, args) => {
            int pid = CurrentPid();
            if (recording == null)
            {
                if (pid > 0) Start(pid);
                else SelectProgram();
            }
            else { if (selectedPid == 0) watch.StopByUser(pid); Stop(); }
        };
        mark.Click += (sender, args) => Mark();
        export.Click += (sender, args) => Export();
        folder.Click += (sender, args) => {
            RefreshReportSize();
            try { Directory.CreateDirectory(reportRoot); Process.Start("explorer.exe", "\"" + reportRoot + "\""); }
            catch (Exception error) { ShowProblem(error); }
        };
        elevate.Click += (sender, args) => Elevate();
        timer.Tick += (sender, args) => Tick();
        mark.Enabled = false;
        latest = Directory.Exists(reportRoot) ? Directory.GetDirectories(reportRoot).OrderByDescending(path => path).FirstOrDefault() : null;
        export.Enabled = latest != null;
        elevate.Enabled = !admin;
        state.Text = "待命 · 点击「选择程序」";
        footer.Text = "退游戏后自动保存报告 ZIP。";
        activity.Text = "录制时显示 CPU 与 I/O 最活跃进程。";
        activity.ForeColor = Style.Light;

        Load += (sender, args) => {
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Bounds = new Rectangle(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height);
        };
        if (!testMode) Shown += (sender, args) => { RefreshReportSize(); Tick(); timer.Start(); };
        FormClosing += HandleClosing;
        FormClosed += (sender, args) => timer.Dispose();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    private static bool IsAdmin()
    {
        using (var identity = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void Elevate()
    {
        try
        {
            var child = Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" });
            if (child != null) { child.Dispose(); Close(); }
        }
        catch (Win32Exception error)
        {
            if (error.NativeErrorCode != 1223) ShowProblem(error);
        }
    }

    private void SelectProgram()
    {
        if (recording != null || saving || exportTask != null)
        {
            MessageBox.Show(this, "请先停止当前录制并等待报告保存。");
            return;
        }
        using (var dialog = new Form { Text = "选择正在运行的程序", ClientSize = new Size(640, 420),
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false })
        {
            var list = new ListBox { Dock = DockStyle.Fill, Font = Font, HorizontalScrollbar = true };
            var entries = new SortedDictionary<string, Tuple<int, string, DateTime>>();
            var background = new SortedDictionary<string, Tuple<int, string, DateTime>>();
            int ownPid;
            using (Process current = Process.GetCurrentProcess()) ownPid = current.Id;
            foreach (Process process in Process.GetProcesses())
            using (process)
            {
                try
                {
                    if (process.Id == ownPid || process.Id == 0) continue;
                    string name = process.ProcessName;
                    string title = process.MainWindowTitle;
                    var candidate = Tuple.Create(process.Id, name, process.StartTime);
                    if (string.Equals(name, Session.Game, StringComparison.OrdinalIgnoreCase))
                        entries["【游戏本体】逃离塔科夫 — " + name + ".exe · PID " + process.Id] = candidate;
                    else if (process.MainWindowHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(title))
                        entries[title + " — " + name + ".exe · PID " + process.Id] = candidate;
                    else
                        background[name + ".exe · PID " + process.Id] = candidate;
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
            list.Items.AddRange(entries.Keys.ToArray());
            var showBackground = new CheckBox { Text = "显示后台进程", Dock = DockStyle.Bottom, Height = 30 };
            showBackground.CheckedChanged += (sender, args) => {
                list.Items.Clear();
                list.Items.AddRange(entries.Keys.ToArray());
                if (showBackground.Checked) list.Items.AddRange(background.Keys.ToArray());
            };
            var begin = Style.Button("开始录制", 110, true);
            begin.Dock = DockStyle.Bottom;
            begin.Enabled = false;
            begin.DialogResult = DialogResult.OK;
            list.SelectedIndexChanged += (sender, args) => begin.Enabled = list.SelectedIndex >= 0;
            dialog.Controls.Add(list);
            dialog.Controls.Add(showBackground);
            dialog.Controls.Add(begin);
            dialog.AcceptButton = begin;
            timer.Stop();
            DialogResult choice;
            try { choice = dialog.ShowDialog(this); }
            finally { timer.Start(); }
            if (choice != DialogResult.OK || list.SelectedItem == null) return;
            string key = (string)list.SelectedItem;
            Tuple<int, string, DateTime> entry;
            if (!entries.TryGetValue(key, out entry)) entry = background[key];
            selectedPid = entry.Item1;
            selectedStart = entry.Item3;
            if (CurrentPid() == 0) { selectedPid = 0; MessageBox.Show(this, "该程序已退出，请重新选择。"); return; }
            Start(selectedPid, entry.Item2);
            if (recording == null) selectedPid = 0;
        }
    }

    private int CurrentPid()
    {
        if (selectedPid == 0) return findGame();
        try
        {
            using (Process process = Process.GetProcessById(selectedPid))
                return process.StartTime == selectedStart ? selectedPid : 0;
        }
        catch (ArgumentException) { return 0; }
        catch (InvalidOperationException) { return 0; }
        catch (Win32Exception) { return 0; }
    }

    private void Start(int pid, string selectedName = null)
    {
        if (saving || exportTask != null || recording != null) return;
        try
        {
            activeProgram = (selectedName ?? gameName) + ".exe";
            recording = new RecordingWorker(reportRoot, selectedName ?? gameName, pid, openFrameWriter, startupCleanup);
            watch.Begin(pid);
            visibleAutoMarks = visibleManualMarks = visibleSamples = 0;
            foreach (var chart in new[] { frames, hardware }) { chart.Values.Clear(); chart.Markers.Clear(); }
            hotkey = RegisterHotKey(Handle, 1, 0x4003, (uint)Keys.F9);
            start.Text = "停止录制";
            mark.Enabled = true;
            elevate.Enabled = export.Enabled = false;
            state.Text = "正在启动采集 · " + (selectedName ?? gameName) + ".exe";
        }
        catch (Exception error) { watch.StopByUser(pid); ShowProblem(error); }
    }

    private void Tick()
    {
        if (saving || exportTask != null) return;
        // Keep the once-per-tick PID lookup with GameWatch on the UI thread, including idle auto-start.
        // The recording worker receives only the selected PID and owns the hardware and disk work.
        int pid = CurrentPid();
        if (recording == null)
        {
            if (selectedPid != 0) { selectedPid = 0; pid = findGame(); }
            bool shouldStart = watch.ShouldStart(pid);
            if (autoTarkov.Checked && admin && shouldStart) Start(pid);
            else state.Text = autoTarkov.Checked
                ? (admin ? "塔科夫自动录制待命" : "自动录制需要管理员模式")
                : "待命 · 点击「选择程序」";
            return;
        }
        if (recording.Completion.IsCompleted)
        {
            watch.StopByUser(pid);
            Stop();
            return;
        }
        if (watch.HasEnded(pid))
        {
            closeWhenSaved = selectedPid == 0 && closeAfterGame.Checked && pid == 0;
            Stop();
            return;
        }
        recording.UpdateGamePid(pid);
        RefreshRecording(recording.Latest);
    }

    private void RefreshRecording(RecordingSnapshot snapshot)
    {
        if (snapshot == null) return;
        if (snapshot.AutomaticMarks > visibleAutoMarks && snapshot.LatestAutomaticMark.HasValue)
        {
            frames.Markers.Add(snapshot.LatestAutomaticMark.Value);
            hardware.Markers.Add(snapshot.LatestAutomaticMark.Value);
            visibleAutoMarks = snapshot.AutomaticMarks;
        }
        if (snapshot.Marks > visibleManualMarks && snapshot.LatestManualMark.HasValue)
        {
            frames.Markers.Add(snapshot.LatestManualMark.Value);
            hardware.Markers.Add(snapshot.LatestManualMark.Value);
            visibleManualMarks = snapshot.Marks;
        }
        if (snapshot.Samples > visibleSamples)
        {
            Render(snapshot.Sample);
            visibleSamples = snapshot.Samples;
        }
        state.Text = activeProgram + " · " + snapshot.Elapsed.ToString(@"hh\:mm\:ss") + " · " + snapshot.FrameStatus;
        gpuState.Text = snapshot.GpuStatus;
        bool warning = !string.IsNullOrEmpty(snapshot.AlertStatus);
        activity.ForeColor = warning ? Style.Amber : Style.Light;
        activity.Text = warning ? "预警 · " + snapshot.AlertStatus : snapshot.ProcessStatus;
        footer.Text = "手动标记 " + snapshot.Marks + "  ·  自动长帧 " + snapshot.AutomaticMarks + "     ·     " +
            (hotkey ? "游戏里按 Ctrl + Alt + F9" : "快捷键不可用，可在窗口点「标记卡顿」");
    }

    private void Render(DisplaySample sample)
    {
        readings[0].Text = Format(sample.Fps, " FPS");
        readings[1].Text = Format(sample.Fps1Low, " FPS");
        readings[2].Text = Format(sample.P99, " ms");
        readings[3].Text = Format(sample.GpuBusy, " ms");
        readings[4].Text = Format(sample.FreeRam / 1024, " GB");
        readings[5].Text = Format(sample.CpuTemp, " °C");
        readings[6].Text = Format(sample.GpuTemp, " °C");
        readings[7].Text = Format(sample.GpuClock, " MHz");
        readings[8].Text = Format(sample.Vram / 1024, " GB");
        readings[9].Text = Format(sample.GpuPower, " W");
        details[0].Text = sample.Count > 0 ? "近两秒 " + sample.Count + " 帧" : "等待帧数据";
        details[1].Text = "至少 100 帧";
        details[2].Text = "最长 " + Format(sample.Worst, " ms");
        details[3].Text = "显示 P99 " + Format(sample.DisplayP99, " ms");
        details[4].Text = "磁盘延迟 " + Format(sample.DiskMs, " ms");
        if (sample.CpuTemp.HasValue)
            details[5].Text = "最忙核 " + Format(sample.Core, "%");
        else
            details[5].Text = !admin ? "固件读取需管理员" : sample.Seconds < 5 ? "等待读取传感器" : "传感器暂无读数";
        details[6].Text = sample.GpuThermalCap == true ? "温度限频中" : "利用率 " + Format(sample.Gpu, "%");
        details[6].ForeColor = sample.GpuThermalCap == true ? Style.Amber : Style.Light;
        details[7].Text = "状态 " + (string.IsNullOrEmpty(sample.GpuState) ? "—" : sample.GpuState);
        details[8].Text = "总计 " + Format(sample.TotalVram / 1024, " GB");
        details[9].Text = sample.GpuPowerCap == true ? "功耗限制生效" : "功耗上限 " + Format(sample.GpuPowerLimit, " W");
        details[9].ForeColor = sample.GpuPowerCap == true ? Style.Amber : Style.Light;
        foreach (var chart in new[] { frames, hardware })
        {
            chart.Values.Add(sample);
            chart.Values.RemoveAll(value => sample.Seconds - value.Seconds > 90);
            chart.Markers.RemoveAll(value => sample.Seconds - value > 90);
            chart.Invalidate();
        }
    }

    private static string Format(double? value, string suffix)
    { return value.HasValue ? value.Value.ToString("0.#") + suffix : "—"; }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312 && message.WParam.ToInt32() == 1) Mark();
        base.WndProc(ref message);
    }

    private void Mark()
    {
        if (recording != null && recording.RequestMark(Stopwatch.GetTimestamp()))
            footer.Text = "已接收标记 " + DateTime.Now.ToString("HH:mm:ss");
    }

    private void HandleClosing(object sender, FormClosingEventArgs args)
    {
        if (IsSystemClose(args.CloseReason))
        {
            closingForSystem = true;
            WaitForShutdownSave(BeginSave() ?? exportTask, 3000);
            return;
        }
        if (recording == null && !saving && exportTask == null) return;
        args.Cancel = true;
        closeWhenSaved = true;
        if (recording != null) Stop();
    }

    private static bool IsSystemClose(CloseReason reason)
    { return reason == CloseReason.WindowsShutDown || reason == CloseReason.TaskManagerClosing; }

    private static bool WaitForShutdownSave(Task task, int timeoutMs)
    {
        try { return task == null || task.Wait(timeoutMs); }
        catch (AggregateException) { return false; }
    }

    private Task<RecordingResult> BeginSave()
    {
        if (recording == null) return saveTask;
        saving = true;
        if (hotkey) UnregisterHotKey(Handle, 1);
        hotkey = false;
        var ended = recording;
        recording = null;
        start.Enabled = mark.Enabled = false;
        state.Text = "正在停止采集并保存报告…";
        gpuState.Text = "";
        ended.RequestStop();
        saveTask = Task.Run(async () => {
            RecordingResult result = await ended.Completion.ConfigureAwait(false);
            if (result.Folder == null) return result;
            try { Archive(result.Folder, Path.Combine(reportRoot, ReportName(result.Folder))); }
            catch (Exception error) { return new RecordingResult(result.Folder, result.Error ?? error); }
            return result;
        });
        return saveTask;
    }

    private async void Stop()
    {
        if (saving || recording == null) return;
        try
        {
            RecordingResult result = await BeginSave();
            if (closingForSystem || IsDisposed) return;
            if (result.Folder != null) latest = result.Folder;
            if (result.Error != null) throw result.Error;
            state.Text = "已保存报告 ZIP";
            footer.Text = "自动报告和原始记录可在「报告文件夹」找到。";
        }
        catch (Exception error)
        {
            if (closingForSystem || IsDisposed) return;
            closeWhenSaved = false;
            state.Text = "报告保存遇到问题";
            ShowProblem(error);
        }
        finally
        {
            saveTask = null;
            saving = false;
            if (!closingForSystem && !IsDisposed)
            {
                start.Enabled = true;
                start.Text = "开始录制";
                elevate.Enabled = !admin;
                export.Enabled = latest != null;
                if (!closeWhenSaved) RefreshReportSize();
            }
        }
        if (closeWhenSaved) Close();
    }

    private static string ReportName(string source)
    { return "塔科夫卡顿报告_" + Path.GetFileName(source) + ".zip"; }

    private void Export()
    {
        if (latest == null || recording != null || saving || exportTask != null) return;
        string source = latest;
        using (var dialog = new SaveFileDialog { Filter = "ZIP 报告 (*.zip)|*.zip",
            FileName = ReportName(source) })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK && recording == null && !saving)
                ExportArchive(source, dialog.FileName);
        }
    }

    private async void ExportArchive(string source, string destination)
    {
        start.Enabled = export.Enabled = elevate.Enabled = false;
        footer.Text = "正在导出报告…";
        try
        {
            exportTask = Task.Run(() => Archive(source, destination));
            await exportTask;
            if (!closingForSystem && !IsDisposed) footer.Text = "已导出，发出 ZIP 即可分享记录。";
        }
        catch (Exception error)
        {
            if (!closingForSystem && !IsDisposed)
            {
                footer.Text = "导出报告失败。";
                ShowProblem(error);
            }
        }
        finally
        {
            if (!closingForSystem && !IsDisposed)
            {
                start.Enabled = true;
                export.Enabled = latest != null;
                elevate.Enabled = !admin;
                if (!closeWhenSaved) RefreshReportSize();
            }
            exportTask = null;
            if (!closingForSystem && !IsDisposed && closeWhenSaved) Close();
        }
    }

    private static void Archive(string source, string path)
    {
        source = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        path = Path.GetFullPath(path);
        if (path.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择录制目录以外的位置保存 ZIP。");
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("录制目录是链接，无法安全导出。");
        string[] names = { "report.txt", TarkovDiagnostics.FileName, "seconds.csv", "frames.csv", "markers.csv",
            "stutter_windows.csv", "cpu_cores.csv", "devices.csv", "observer.csv", "process_index.csv",
            "process_samples.csv", "process_spikes.csv" };
        foreach (string name in names)
        {
            string input = Path.Combine(source, name);
            if (File.Exists(input) && (File.GetAttributes(input) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("录制包含链接文件，无法安全导出。");
        }
        try { TarkovDiagnostics.Write(source, Path.Combine(source, TarkovDiagnostics.FileName)); }
        catch (Exception error) { Trace.WriteLine("Diagnostics unavailable: " + error.GetType().Name); }
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(staging, ZipArchiveMode.Create, System.Text.Encoding.UTF8))
                foreach (string name in names)
                {
                    string input = Path.Combine(source, name);
                    if (File.Exists(input)) archive.CreateEntryFromFile(input, name, CompressionLevel.Fastest);
                }
            if (File.Exists(path)) File.Replace(staging, path, null);
            else File.Move(staging, path);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    private async void RefreshReportSize()
    {
        if (readingReportSize) { reportSizeDirty = true; return; }
        readingReportSize = true;
        try
        {
            do
            {
                reportSizeDirty = false;
                string value;
                try
                {
                    long bytes = await Task.Run(() => ReportDirectoryBytes(reportRoot));
                    value = "报告目录 " + (bytes / 1048576.0).ToString("0.#") + " MiB";
                }
                catch (IOException) { value = "报告目录大小不可用"; }
                catch (UnauthorizedAccessException) { value = "报告目录大小不可用"; }
                if (closingForSystem || IsDisposed) return;
                reportSize.Text = value;
            }
            while (reportSizeDirty);
        }
        finally { readingReportSize = false; }
    }

    private static long ReportDirectoryBytes(string root)
    {
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            foreach (FileSystemInfo entry in pending.Pop().EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var directory = entry as DirectoryInfo;
                if (directory != null) pending.Push(directory);
                else total += ((FileInfo)entry).Length;
            }
        }
        return total;
    }

    private void ShowProblem(Exception error)
    { MessageBox.Show(this, error.Message, "记录器遇到问题", MessageBoxButtons.OK, MessageBoxIcon.Warning); }

    public static void Test(string folder)
    {
        var visualEvents = DiagnosisWindow.ReadEvents(new[] {
            "会话 2026-12-01T23:59:55+08:00 至 2026-12-02T00:01:00+08:00",
            "  00:00:07.000 · 连续三次采样均比前五次中位数低至少 30%（190 FPS → 101 FPS）",
            "长帧 12-01 23:59:59.000 → 12-02 00:00:01.090  2090.3 ms",
            "  可用内存 1934.9 MiB",
            "12-02 00:00:13.000 +08:00  游戏连接错误 [application] connection timed out"
        });
        if (visualEvents.Length != 3 || visualEvents[0].Category != "瞬时卡顿" || !visualEvents[0].Details.Contains("1934.9")
            || visualEvents[1].Time.Day != 2 || visualEvents[2].Category != "掉线")
            throw new InvalidOperationException("Visual report timeline parsing failed");
        var alerts = new HardwareAlerts();
        var hot = new Sample { Time = DateTimeOffset.Now, CpuTemp = 96, Gpu = 100 };
        alerts.Update(hot);
        alerts.Update(hot);
        if (alerts.Active.Length != 0) throw new InvalidOperationException("Premature hardware alert");
        alerts.Update(hot);
        alerts.Update(hot);
        if (alerts.Active != "CPU 高温（≥95°C）" || !alerts.Report.Contains("  1 次"))
            throw new InvalidOperationException("Hardware alert trigger, deduplication or GPU load classification failed");
        var clear = new Sample();
        alerts.Update(clear);
        alerts.Update(clear);
        if (alerts.Active.Length == 0) throw new InvalidOperationException("Premature hardware alert clear");
        alerts.Update(clear);
        if (alerts.Active.Length != 0) throw new InvalidOperationException("Hardware alert did not clear");
        Directory.CreateDirectory(folder);
        string sizeRoot = Path.Combine(folder, "report-size");
        if (ReportDirectoryBytes(sizeRoot) != 0) throw new InvalidOperationException("Missing report directory is not zero");
        string nested = Path.Combine(sizeRoot, "raw");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(sizeRoot, "archive.zip"), new byte[13]);
        File.WriteAllBytes(Path.Combine(nested, "sample.csv"), new byte[8]);
        if (ReportDirectoryBytes(sizeRoot) != 21) throw new InvalidOperationException("Report size did not include ZIP and raw files");
        string findGameTiming = MeasureFindGame();
        string traceCleanupCheck = TarkovTraceCleanup.Test();
        var mutableSample = new Sample { Gpu = 17, GpuState = "P2" };
        var displayCopy = new DisplaySample(mutableSample);
        mutableSample.Gpu = 99;
        mutableSample.GpuState = "P8";
        if (displayCopy.Gpu != 17 || displayCopy.GpuState != "P2")
            throw new InvalidOperationException("Published UI sample changed with the collector sample");
        if (!IsSystemClose(CloseReason.WindowsShutDown) || !IsSystemClose(CloseReason.TaskManagerClosing)
            || IsSystemClose(CloseReason.UserClosing) || IsSystemClose(CloseReason.ApplicationExitCall))
            throw new InvalidOperationException("Shutdown close reasons failed");
        var unfinishedSave = new TaskCompletionSource<bool>();
        if (WaitForShutdownSave(unfinishedSave.Task, 30))
            throw new InvalidOperationException("Shutdown did not time out on unfinished save");
        unfinishedSave.SetResult(true);
        if (!WaitForShutdownSave(unfinishedSave.Task, 30))
            throw new InvalidOperationException("Shutdown did not recognize completed save");
        NvidiaCapture.TestRetryPolicy();
        NvidiaCapture.TestInventory(Application.ExecutablePath);
        ProcessAudit.TestSelection();
        ProcessAudit.TestGpuEngineIdentity();
        FrameOutput.Test();
        Session.TestFrameDrainOnStop(Path.Combine(folder, "frame-drain"));
        TarkovProgram.TestJobCleanup(folder);
        var detection = new GameWatch();
        if (detection.ShouldStart(0) || !detection.ShouldStart(42)) throw new InvalidOperationException("Game launch detection");
        detection.Begin(42);
        if (detection.HasEnded(42) || detection.HasEnded(0) || !detection.HasEnded(0)) throw new InvalidOperationException("Game exit detection");
        detection.StopByUser(42);
        if (detection.ShouldStart(42) || detection.ShouldStart(0) || !detection.ShouldStart(51))
            throw new InvalidOperationException("Manual stop should wait for next game launch");
        var parser = new FrameReader();
        parser.Parse("Application,ProcessID,SwapChainAddress,Runtime,msBetweenPresents,QPCTime");
        var first = parser.Parse("EscapeFromTarkov.exe,44,0x000C,DXGI,12.5,123");
        var second = parser.Parse("EscapeFromTarkov.exe,44,0x000C,DXGI,80,145");
        if (first == null || second == null || first.Qpc != 123 || second.Ms != 80)
            throw new InvalidOperationException("PresentMon CSV parsing failed");
        var synthetic = new Sample();
        FrameReader.Summarize(synthetic, new[] { first, second }, 44);
        if (synthetic.P99 != 80 || synthetic.Over50 != 1 || synthetic.Count != 2)
            throw new InvalidOperationException("Frame aggregation failed");
        long marker = 20 * Stopwatch.Frequency;
        var windowTest = new StutterWindow(marker, DateTimeOffset.Now, 20);
        first.Qpc = marker - 10 * Stopwatch.Frequency;
        second.Qpc = marker - 2 * Stopwatch.Frequency;
        windowTest.Add(first);
        windowTest.Add(second);
        windowTest.Add(new Sample { Seconds = 22, CpuTemp = 87, GpuThermalCap = true });
        string[] windowColumns = windowTest.Csv(marker + 3 * Stopwatch.Frequency).Split(',');
        if (windowColumns[6] != "3" || windowColumns[7] != "12.5" || windowColumns[8] != "80"
            || windowColumns[16] != "87" || windowColumns[25] != "1")
            throw new InvalidOperationException("Marker context summary failed");
        var gpuTest = GpuReading.ParseNvidia("GPU,616.92,50,12,4000,8000,74,N/A,1000,2000,32,N/A,P2,0x0000000000000064,Not Active,Active,N/A", marker);
        if (gpuTest == null || gpuTest.Temp != 74 || gpuTest.Power != 32
            || gpuTest.ThermalCap != true || gpuTest.PowerCap != true || gpuTest.VramTemp.HasValue)
            throw new InvalidOperationException("NVIDIA temperature/clock/power parsing failed");
        var basicGpu = GpuReading.ParseNvidia("GPU,500.22,50,4000,8000,74,1000,32", marker, true);
        if (basicGpu == null || basicGpu.Temp != 74 || basicGpu.Power != 32 || basicGpu.Vram != 4000
            || basicGpu.ThermalCap.HasValue || basicGpu.PowerCap.HasValue)
            throw new InvalidOperationException("NVIDIA basic output parsing failed");
        if (GpuReading.ParseNvidia("GPU,500.22,N/A,N/A,N/A,N/A,N/A,N/A", marker, true) != null)
            throw new InvalidOperationException("Missing NVIDIA data was treated as valid");
        string network = ProcessAudit.NetworkRow("time,2.5,", "adapter, \"test\"", 1.25, 2.5, 3, 4);
        if (network != "time,2.5,network,\"adapter, \"\"test\"\"\",,,,1.25,2.5,3,4")
            throw new InvalidOperationException("Network CSV columns failed");
        string replay = Path.Combine(folder, "presentmon-replay.csv");
        if (File.Exists(replay))
        {
            var realParser = new FrameReader();
            var real = File.ReadLines(replay).Select(realParser.Parse).FirstOrDefault(frame => frame != null);
            if (real == null || real.Pid <= 0 || real.Qpc <= 0 || real.Ms <= 0 || !real.GpuActive.HasValue)
                throw new InvalidOperationException("PresentMon test trace CSV parsing failed");
        }
        Sample live = null;
        string reportFolder;
        string frameState;
        using (var process = Process.GetCurrentProcess())
        using (var capture = new Session(folder, process.ProcessName))
        {
            capture.Tick(process.Id);
            capture.Mark(Stopwatch.GetTimestamp());
            for (int i = 0; i < 4; i++)
            {
                System.Threading.Thread.Sleep(1000);
                live = capture.Tick(process.Id);
            }
            if (!live.Cpu.HasValue || !live.Core.HasValue || !live.TotalRam.HasValue || !live.Read.HasValue)
                throw new InvalidOperationException("Windows telemetry is missing");
            frameState = capture.FrameStatus(live.GamePid);
            reportFolder = capture.Folder;
        }
        string zip = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllText(Path.Combine(reportFolder, "unrelated-test.txt"), "Do not include");
        string nestedZip = Path.Combine(reportFolder, "nested.zip");
        try
        {
            Archive(reportFolder, nestedZip);
            throw new InvalidOperationException("Export accepted an output inside its input directory");
        }
        catch (IOException error)
        {
            if (!error.Message.Contains("录制目录以外") || File.Exists(nestedZip)) throw;
        }
        Archive(reportFolder, zip);
        using (var archive = ZipFile.OpenRead(zip))
        {
            if (archive.Entries.Count != 12 || archive.GetEntry("unrelated-test.txt") != null || archive.GetEntry(TarkovDiagnostics.FileName) == null
                || archive.GetEntry("markers.csv") == null || archive.GetEntry("frames.csv") == null
                || archive.GetEntry("stutter_windows.csv") == null || archive.GetEntry("process_samples.csv") == null)
                throw new InvalidOperationException("Report packaging failed");
            using (var reader = new StreamReader(archive.GetEntry(TarkovDiagnostics.FileName).Open()))
            {
                string generic = reader.ReadToEnd();
                if (!generic.Contains("程序性能诊断 · TarkovMonitor.exe") || !generic.Contains("当前目标没有专用解析器")
                    || generic.Contains("Unity 崩溃文件"))
                    throw new InvalidOperationException("Generic target did not produce an app-specific report");
            }
        }
        string reportContents = File.ReadAllText(Path.Combine(reportFolder, "report.txt"));
        if (!reportContents.Contains("进程采样已筛选 · 规则 v1"))
            throw new InvalidOperationException("Report did not include the process selection rule version");
        if (!reportContents.Contains("NVIDIA 设备列表") || !reportContents.Contains("NVIDIA 实际采集索引"))
            throw new InvalidOperationException("Report did not include NVIDIA inventory and monitored index");
        if (!reportContents.Contains("游戏 PID 的 GPU Engine LUID"))
            throw new InvalidOperationException("Report did not include the game GPU Engine LUID summary");
        if (File.ReadLines(Path.Combine(reportFolder, "process_index.csv")).Skip(1).Count() < 10
            || !File.ReadLines(Path.Combine(reportFolder, "cpu_cores.csv")).Skip(1).Any()
            || !File.ReadLines(Path.Combine(reportFolder, "devices.csv")).Skip(1).Any()
            || !File.ReadLines(Path.Combine(reportFolder, "observer.csv")).Skip(1).Any())
            throw new InvalidOperationException("Process / CPU / device collection did not produce data");
        string automationFolder = Path.Combine(folder, "automation");
        int probe = 0;
        double uiResponseMs;
        using (var blocked = new System.Threading.ManualResetEvent(false))
        using (var release = new System.Threading.ManualResetEvent(false))
        using (var window = new MonitorWindow(automationFolder, "TarkovRecorderTestDummy", () => probe, true,
            path => new SlowTestWriter(path, blocked, release)))
        {
            window.Show();
            Size defaultSize = window.Size;
            window.Size = window.MinimumSize;
            window.gpuState.Text = "GPU 采集不可用";
            window.PerformLayout();
            if (window.state.Right > window.gpuState.Left || window.gpuState.Right > window.closeAfterGame.Left)
                throw new InvalidOperationException("Status labels overlap at minimum window size");
            window.Size = defaultSize;
            window.gpuState.Text = "";
            live.Fps = synthetic.Fps;
            live.P99 = synthetic.P99;
            live.Worst = synthetic.Worst;
            window.Render(new DisplaySample(live));
            Application.DoEvents();
            using (var bitmap = new Bitmap(window.Width, window.Height))
            {
                window.DrawToBitmap(bitmap, new Rectangle(0, 0, window.Width, window.Height));
                bitmap.Save(Path.Combine(folder, "window.png"));
            }
            window.latest = reportFolder;
            string exportPath = Path.Combine(folder, "manual-export.zip");
            var previousContext = System.Threading.SynchronizationContext.Current;
            using (var context = new WindowsFormsSynchronizationContext())
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    window.ExportArchive(reportFolder, exportPath);
                    if (window.exportTask == null || window.start.Enabled || window.export.Enabled)
                        throw new InvalidOperationException("Export did not disable recording and export controls");
                    var exportWait = Stopwatch.StartNew();
                    while (window.exportTask != null && exportWait.ElapsedMilliseconds < 10000)
                    {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(20);
                    }
                    if (window.exportTask != null || !window.start.Enabled || !window.export.Enabled || !File.Exists(exportPath))
                        throw new InvalidOperationException("Async export did not restore controls or produce a ZIP");
                }
                finally { System.Threading.SynchronizationContext.SetSynchronizationContext(previousContext); }
            }
            window.Tick();
            if (window.recording != null) throw new InvalidOperationException("Started without the game");
            probe = 42;
            window.Tick();
            if (window.recording != null) throw new InvalidOperationException("Automatic recording must be opt-in");
            window.autoTarkov.Checked = true;
            window.Tick();
            if (window.recording == null) throw new InvalidOperationException("Automatic recording did not start");
            window.Mark();
            uiResponseMs = CheckWindowDuringBlockedFlush(window, blocked, release);
            var sampleWait = Stopwatch.StartNew();
            RecordingSnapshot snapshot;
            do
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
                snapshot = window.recording.Latest;
            }
            while ((snapshot == null || snapshot.Marks != 1) && sampleWait.ElapsedMilliseconds < 10000);
            if (snapshot == null || snapshot.Marks != 1 || snapshot.Samples < 1 || !snapshot.LatestManualMark.HasValue
                || string.IsNullOrEmpty(snapshot.FrameStatus) || string.IsNullOrEmpty(snapshot.GpuStatus)
                || string.IsNullOrEmpty(snapshot.ProcessStatus))
                throw new InvalidOperationException("Recording worker did not publish sample and marker state");
            probe = 0;
            window.Tick();
            if (window.recording == null) throw new InvalidOperationException("Transient game absence was not debounced");
            window.Tick();
            var wait = Stopwatch.StartNew();
            while (!window.IsDisposed && wait.ElapsedMilliseconds < 10000)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
            }
            if (!window.IsDisposed || Directory.GetFiles(automationFolder, "*.zip").Length != 1)
                throw new InvalidOperationException("Game exit did not save a ZIP and close recorder");
        }
        File.WriteAllText(Path.Combine(folder, "result.txt"), "PASS\nArchive input/output isolation and report file allowlist: PASS\nNon-Tarkov process session and archived diagnosis: PASS\nHardware alert trigger, deduplication and recovery: PASS\nAsync export, shutdown wait, NVIDIA retry policy: PASS"
            + "\nFrame enqueue during blocked flush, queue limit, stop drain, force-killed Job Object owner: PASS"
            + "\nImmutable UI sample, worker snapshot and marker publication: PASS"
            + "\nSlow frame writer: UI posted message handled in " + Sample.N(uiResponseMs) + " ms while flush blocked"
            + "\n" + findGameTiming + "\n" + traceCleanupCheck + "\nPID " + live.GamePid
            + "\nReport size includes both archives and raw files: PASS"
            + "\nTop-N ranking, metric floors, mandatory samples, ten-batch hold and report version: PASS"
            + "\nNVIDIA inventory parsing, timeout and report fields: PASS"
            + "\nGPU Engine game PID / LUID grouping and report field: PASS"
            + "\nGPU " + Sample.N(live.Gpu) + ", " + Sample.N(live.GpuTemp) + " C, " + Sample.N(live.GpuPower) + " W"
            + "\nCPU " + Sample.N(live.CpuTemp) + " C " + live.TemperatureSource + ", " + Sample.N(live.CpuMhz) + " MHz"
            + "\n" + frameState + "\n" + zip);
    }

    private static string MeasureFindGame()
    {
        var elapsed = new double[20];
        var clock = new Stopwatch();
        for (int i = 0; i < elapsed.Length; i++)
        {
            clock.Restart();
            Session.FindGame();
            clock.Stop();
            elapsed[i] = clock.Elapsed.TotalMilliseconds;
        }
        Array.Sort(elapsed);
        if (Session.FindGame("TarkovMissing-" + Guid.NewGuid().ToString("N")) != 0)
            throw new InvalidOperationException("FindGame matched an unrelated process");
        return "FindGame on STA thread (20 calls): median " + Sample.N((elapsed[9] + elapsed[10]) / 2)
            + " ms, p95 " + Sample.N(elapsed[18]) + " ms, max " + Sample.N(elapsed[19]) + " ms";
    }

    private sealed class SlowTestWriter : StreamWriter
    {
        private readonly System.Threading.ManualResetEvent blocked, release;
        private int flushes;

        public SlowTestWriter(string path, System.Threading.ManualResetEvent blocked, System.Threading.ManualResetEvent release)
            : base(path, false, new System.Text.UTF8Encoding(false))
        { this.blocked = blocked; this.release = release; }

        public override void Flush()
        {
            if (++flushes == 2)
            {
                blocked.Set();
                if (!release.WaitOne(7000)) throw new TimeoutException("Test writer was not released");
            }
            base.Flush();
        }
    }

    private static double CheckWindowDuringBlockedFlush(MonitorWindow window,
        System.Threading.ManualResetEvent blocked, System.Threading.ManualResetEvent release)
    {
        try
        {
            if (!blocked.WaitOne(5000)) throw new TimeoutException("Injected frame writer did not block");
            var watch = Stopwatch.StartNew();
            double? handled = null;
            window.BeginInvoke((Action)(() => { handled = watch.Elapsed.TotalMilliseconds; }));
            while (!handled.HasValue && watch.ElapsedMilliseconds < 1000)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(1);
            }
            if (!handled.HasValue || handled.Value >= 1000 || window.recording.Latest != null)
                throw new InvalidOperationException("Window did not handle its message while sampling was blocked");
            return handled.Value;
        }
        finally { release.Set(); }
    }
}

static class TarkovProgram
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--diagnose")
        {
            try { TarkovDiagnostics.Write(args[1], args[2]); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }
        if (args.Length == 1 && args[0] == "--self-test-job-child")
        {
            System.Threading.Thread.Sleep(30000);
            return 0;
        }
        if (args.Length == 2 && args[0] == "--self-test-job-owner")
            return RunJobOwner(args[1]);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 2 && args[0] == "--self-test")
        {
            try { MonitorWindow.Test(args[1]); return 0; }
            catch (Exception error) { File.WriteAllText(Path.Combine(args[1], "result.txt"), error.ToString()); return 1; }
        }
        Application.Run(new MonitorWindow());
        return 0;
    }

    private static int RunJobOwner(string signal)
    {
        using (var first = Feed.Start(Application.ExecutablePath, "--self-test-job-child", line => { }))
        using (var second = Feed.Start(Application.ExecutablePath, "--self-test-job-child", line => { }))
        {
            File.WriteAllLines(signal + ".tmp", new[] { first.Process.Id.ToString(), second.Process.Id.ToString() });
            File.Move(signal + ".tmp", signal);
            System.Threading.Thread.Sleep(15000);
        }
        return 0;
    }

    internal static void TestJobCleanup(string folder)
    {
        string signal = Path.Combine(folder, "job-" + Guid.NewGuid().ToString("N") + ".pids");
        var children = new List<Process>();
        using (var owner = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
            "--self-test-job-owner \"" + signal + "\"") { UseShellExecute = false, CreateNoWindow = true }))
        {
            try
            {
                var wait = Stopwatch.StartNew();
                while (!File.Exists(signal) && !owner.HasExited && wait.ElapsedMilliseconds < 6000)
                    System.Threading.Thread.Sleep(30);
                if (!File.Exists(signal)) throw new InvalidOperationException("Job Object test owner did not start children");
                foreach (string pid in File.ReadAllLines(signal)) children.Add(Process.GetProcessById(int.Parse(pid)));
                if (children.Count != 2 || children.Any(child => child.HasExited))
                    throw new InvalidOperationException("Job Object test children were not running");
                owner.Kill();
                if (!owner.WaitForExit(3000) || children.Any(child => !child.WaitForExit(3000)))
                    throw new InvalidOperationException("A test child survived its force-killed Job Object owner");
            }
            finally
            {
                if (!owner.HasExited) owner.Kill();
                foreach (Process child in children)
                {
                    if (!child.HasExited) child.Kill();
                    child.Dispose();
                }
            }
        }
    }
}
