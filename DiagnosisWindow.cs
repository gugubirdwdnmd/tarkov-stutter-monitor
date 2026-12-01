using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

sealed class DiagnosisEvent
{
    public DateTimeOffset Time;
    public string Title, Category, Details;
    public override string ToString() { return Time.ToString("HH:mm:ss") + "   " + Category + "   " + Title; }
}

sealed class DiagnosisWindow : Form
{
    private static readonly string[] Categories = { "瞬时卡顿", "持续掉帧", "崩溃", "掉线" };
    private readonly DiagnosisEvent[] events;
    private readonly ListBox timeline = new ListBox();
    private readonly TextBox details = new TextBox();
    private int category = -1;

    internal static DiagnosisEvent[] ReadEvents(string[] lines)
    {
        var events = new List<DiagnosisEvent>();
        string session = lines.FirstOrDefault(line => line.StartsWith("会话 ", StringComparison.Ordinal));
        DateTimeOffset start, end;
        string[] bounds = (session ?? "").Replace("会话 ", "").Split(new[] { " 至 " }, StringSplitOptions.None);
        if (bounds.Length != 2 || !DateTimeOffset.TryParse(bounds[0], out start)
            || !DateTimeOffset.TryParse(bounds[1], out end)) return events.ToArray();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            Match match = Regex.Match(line, @"^(?<hitch>长帧 )?(?<date>\d\d-\d\d) (?<time>\d\d:\d\d:\d\d\.\d+)(?: [+-]\d\d:\d\d)?\s+(?<text>.+)$");
            bool drop = false;
            if (!match.Success)
            {
                match = Regex.Match(line, @"^  (?<time>\d\d:\d\d:\d\d\.\d+) · (?<text>连续三次采样.+)$");
                drop = match.Success;
            }
            TimeSpan clock;
            if (!match.Success || !TimeSpan.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, out clock)) continue;
            var time = new DateTimeOffset(start.Date.Add(clock), start.Offset);
            if (time < start && end.Date > start.Date && (drop || match.Groups["date"].Value != start.ToString("MM-dd")))
                time = time.AddDays(1);
            string title = match.Groups["text"].Value.Trim();
            string kind = "系统记录";
            string explain = line.Trim();
            if (match.Groups["hitch"].Success)
            {
                kind = Categories[0];
                Match length = Regex.Match(title, @"\d+(?:\.\d+)? ms");
                title = length.Success ? "画面间隔 " + length.Value : "画面间隔过长";
                explain += Environment.NewLine + string.Join(Environment.NewLine,
                    lines.Skip(i + 1).TakeWhile(value => value.StartsWith("  ", StringComparison.Ordinal)).Select(value => value.Trim()));
                explain += Environment.NewLine + Environment.NewLine + "同一时间出现的占用变化只能提供线索。若当时正在加载、切屏或结算，请结合操作判断。";
            }
            else if (drop) kind = Categories[1];
            else if (title.StartsWith("游戏连接错误", StringComparison.Ordinal)) kind = Categories[3];
            else if (Regex.IsMatch(title, @"^Unity|Application Error|APPCRASH|BEX64|nvlddmkm|LiveKernelEvent", RegexOptions.IgnoreCase)) kind = Categories[2];
            events.Add(new DiagnosisEvent { Time = time, Category = kind, Title = title, Details = explain });
        }
        return events.OrderBy(item => item.Time).ToArray();
    }

    public DiagnosisWindow(string reportPath)
    {
        string[] lines = File.ReadAllLines(reportPath);
        events = ReadEvents(lines);
        string session = lines.FirstOrDefault(line => line.StartsWith("会话 ", StringComparison.Ordinal));
        string stamp = session == null || session.Length < 19 ? "" : " · " + session.Substring(3, 16).Replace('T', ' ');
        Text = "已结束的录制" + stamp;
        ClientSize = new Size(1020, 670);
        MinimumSize = new Size(800, 520);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Style.Background;
        ForeColor = Style.Text;
        Font = Style.Font(10);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), RowCount = 4, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 116));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        Controls.Add(layout);
        layout.Controls.Add(Style.Label(lines.FirstOrDefault() ?? Text, 20, Style.Text, true), 0, 0);
        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        for (int i = 0; i < Categories.Length; i++)
        {
            int index = i;
            string label = Categories[i];
            string summary = lines.FirstOrDefault(line => line.StartsWith(label + "：", StringComparison.Ordinal));
            string fallback = label == "掉线" ? "没有此程序的专用连接日志" : "请查看报告的数据覆盖";
            string shortSummary = summary == null ? fallback : summary.Substring(label.Length + 1).Split('。')[0];
            if (i == 0) shortSummary = shortSummary.Split('（')[0];
            if ((i == 2 || i == 3) && shortSummary.StartsWith("未匹配", StringComparison.Ordinal))
                shortSummary = "未发现相关记录";
            var card = Style.Button(label + Environment.NewLine + shortSummary, 100);
            card.Dock = DockStyle.Fill;
            card.Click += (sender, args) => { category = index; RefreshEvents(); };
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            cards.Controls.Add(card, i, 0);
        }
        layout.Controls.Add(cards, 0, 1);
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.Controls.Add(Style.Label("事件时间轴", 13, Style.Text, true), 0, 0);
        body.Controls.Add(Style.Label("选中事件的现场证据", 13, Style.Text, true), 1, 0);
        timeline.Dock = DockStyle.Fill;
        timeline.IntegralHeight = false;
        timeline.HorizontalScrollbar = true;
        timeline.BackColor = Style.Surface;
        timeline.ForeColor = Style.Text;
        timeline.SelectedIndexChanged += (sender, args) => {
            var selected = timeline.SelectedItem as DiagnosisEvent;
            if (selected != null) details.Text = selected.ToString() + Environment.NewLine + Environment.NewLine + selected.Details;
        };
        details.Dock = DockStyle.Fill;
        details.Multiline = details.ReadOnly = true;
        details.ScrollBars = ScrollBars.Vertical;
        details.BackColor = Style.Surface;
        details.ForeColor = Style.Text;
        body.Controls.Add(timeline, 0, 1);
        body.Controls.Add(details, 1, 1);
        layout.Controls.Add(body, 0, 2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill };
        var all = Style.Button("全部事件", 108);
        all.Click += (sender, args) => { category = -1; RefreshEvents(); };
        var raw = Style.Button("查看原始报告", 130);
        raw.Click += (sender, args) => {
            try { Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true }); }
            catch (Exception error) { MessageBox.Show(this, error.Message); }
        };
        actions.Controls.AddRange(new Control[] { all, raw });
        layout.Controls.Add(actions, 0, 3);
        RefreshEvents();
    }

    private void RefreshEvents()
    {
        timeline.BeginUpdate();
        timeline.Items.Clear();
        timeline.Items.AddRange(events.Where(item => category < 0 || item.Category == Categories[category]).ToArray());
        timeline.EndUpdate();
        if (timeline.Items.Count > 0) timeline.SelectedIndex = 0;
        else details.Text = "这份报告里没有可定位的事件。查看上方结论或原始报告中的数据覆盖。";
    }
}
