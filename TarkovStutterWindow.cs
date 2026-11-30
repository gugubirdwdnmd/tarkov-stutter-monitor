using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

sealed class StutterWindow
{
    public const int Before = 15;
    public const int Radius = 5;
    public const string Header = "marker_time,marker_seconds,game_pid,swap_chain,incident_frame_count,baseline_frame_count,post_capture_seconds,baseline_p99_ms,incident_p99_ms,max_frame_ms,frames_at_least_50ms,dropped_presents,baseline_gpu_active_avg_ms,incident_gpu_active_avg_ms,incident_display_p99_ms,peak_cpu_core_pct,peak_cpu_temp_c,peak_gpu_load_pct,peak_gpu_temp_c,peak_gpu_power_w,min_gpu_clock_mhz,peak_vram_mib,min_available_ram_mib,peak_disk_transfer_ms,peak_pages_input_s,gpu_thermal_cap_samples,gpu_power_cap_samples,marker_type";
    private readonly List<Frame> frames = new List<Frame>();
    private readonly List<Sample> samples = new List<Sample>();
    public readonly long Qpc;
    private readonly DateTimeOffset time;
    private readonly double seconds;
    private readonly string type;

    public StutterWindow(long qpc, DateTimeOffset time, double seconds, string type = "stutter")
    { Qpc = qpc; this.time = time; this.seconds = seconds; this.type = type; }

    private double Since(long qpc) { return (qpc - Qpc) / (double)Stopwatch.Frequency; }
    public bool Ready(long now) { return Since(now) >= Radius + 2; }

    public void Add(Frame frame)
    {
        double offset = Since(frame.Qpc);
        if (offset >= -Before && offset <= Radius) frames.Add(frame);
    }

    public void Add(Sample sample)
    {
        if (Math.Abs(sample.Seconds - seconds) <= Radius) samples.Add(sample);
    }

    public string Csv(long ended)
    {
        var window = frames.Where(frame => Since(frame.Qpc) >= -Radius && Since(frame.Qpc) <= Radius).ToList();
        var main = window.GroupBy(frame => new { frame.Pid, frame.Chain })
            .OrderByDescending(group => group.Count()).FirstOrDefault();
        var incident = new Sample();
        var baseline = new Sample();
        if (main != null)
        {
            FrameReader.Summarize(incident, main, main.Key.Pid, main.Key.Chain);
            FrameReader.Summarize(baseline, frames.Where(frame => Since(frame.Qpc) < -Radius), main.Key.Pid, main.Key.Chain);
        }
        return string.Join(",", new[] {
            time.ToString("o"), Sample.N(seconds), main == null ? "" : main.Key.Pid.ToString(),
            incident.Chain, incident.Count.ToString(), baseline.Count.ToString(),
            Sample.N(Math.Max(0, Math.Min(Radius, Since(ended)))), Sample.N(baseline.P99),
            Sample.N(incident.P99), Sample.N(incident.Worst), incident.Over50.ToString(), Sample.N(incident.Dropped),
            Sample.N(baseline.GpuBusy), Sample.N(incident.GpuBusy), Sample.N(incident.DisplayP99),
            Peak(sample => sample.Core), Peak(sample => sample.CpuTemp), Peak(sample => sample.Gpu),
            Peak(sample => sample.GpuTemp), Peak(sample => sample.GpuPower), Minimum(sample => sample.GpuClock),
            Peak(sample => sample.Vram), Minimum(sample => sample.FreeRam), Peak(sample => sample.DiskMs),
            Peak(sample => sample.PagesIn), Flags(sample => sample.GpuThermalCap), Flags(sample => sample.GpuPowerCap), type });
    }

    private string Peak(Func<Sample, double?> get)
    { return Sample.N(samples.Select(get).DefaultIfEmpty().Max()); }
    private string Minimum(Func<Sample, double?> get)
    { return Sample.N(samples.Select(get).DefaultIfEmpty().Min()); }
    private string Flags(Func<Sample, bool?> get)
    {
        var readings = samples.Select(get).Where(value => value.HasValue).ToList();
        return readings.Count > 0 ? readings.Count(value => value.Value).ToString() : "";
    }
}
