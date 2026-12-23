using System.Globalization;
using System.Net;
using System.Text;

namespace GpuCodecCompare.Core.Hardware;

public sealed record OsdRecordedSample(
    DateTime TimestampLocal,
    double ElapsedSec,
    OsdDecodeMode Mode,
    string ActiveHardware,
    string GpuName,
    double? GpuPowerWatts,
    string CpuName,
    double? CpuPowerWatts,
    double DecodePercent,
    double EncodePercent,
    double Render3DPercent,
    string ActiveProcess,
    string MediaType,
    string MediaSource,
    string MediaCodec,
    string MediaResolutionFps,
    string MediaTitle);

public sealed record OsdExportResult(
    string CsvPath,
    string HtmlPath,
    int SampleCount,
    double DurationSec);

/// <summary>
/// Thread-safe time-series recorder for the real-time OSD overlay.
/// Captures GPU + CPU power, decoder/encoder/3D engine utilization, active mode,
/// and media codec metadata every tick, then exports UTF-8 BOM CSV + interactive SVG HTML report.
/// </summary>
public sealed class OsdSessionRecorder
{
    private readonly object _gate = new();
    private readonly List<OsdRecordedSample> _samples = [];
    private DateTime _startedLocal;
    private bool _isRecording;

    public bool IsRecording
    {
        get { lock (_gate) return _isRecording; }
    }

    public int SampleCount
    {
        get { lock (_gate) return _samples.Count; }
    }

    public double ElapsedSeconds
    {
        get
        {
            lock (_gate)
            {
                return _isRecording ? Math.Max(0, (DateTime.Now - _startedLocal).TotalSeconds) : 0;
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            _samples.Clear();
            _startedLocal = DateTime.Now;
            _isRecording = true;
        }
    }

    public void Append(OsdDisplaySnapshot snap)
    {
        lock (_gate)
        {
            if (!_isRecording) return;
            DateTime now = DateTime.Now;
            double elapsed = Math.Max(0, (now - _startedLocal).TotalSeconds);

            string mediaType = "";
            string mediaSource = "";
            string mediaCodec = "";
            string mediaRes = "";
            string mediaTitle = "";
            if (snap.Stream != null)
            {
                mediaType = snap.Stream.IsLocalFile ? "本地视频" : "网页流媒体";
                mediaSource = snap.Stream.SiteHost ?? "";
                mediaCodec = snap.Stream.Codec.DisplayLine;
                mediaRes = snap.Stream.ResolutionFpsText;
                mediaTitle = snap.Stream.PageTitle ?? "";
            }

            _samples.Add(new OsdRecordedSample(
                TimestampLocal: now,
                ElapsedSec: Math.Round(elapsed, 2),
                Mode: snap.Mode,
                ActiveHardware: snap.HardwareName,
                GpuName: snap.GpuName,
                GpuPowerWatts: snap.GpuPowerWatts,
                CpuName: snap.CpuName,
                CpuPowerWatts: snap.CpuPowerWatts,
                DecodePercent: Math.Round(snap.DecodePercent, 1),
                EncodePercent: Math.Round(snap.EncodePercent, 1),
                Render3DPercent: Math.Round(snap.Render3DPercent, 1),
                ActiveProcess: snap.ActiveProcessText,
                MediaType: mediaType,
                MediaSource: mediaSource,
                MediaCodec: mediaCodec,
                MediaResolutionFps: mediaRes,
                MediaTitle: mediaTitle));
        }
    }

    public OsdExportResult? StopAndExport(string outputDir)
    {
        List<OsdRecordedSample> copy;
        DateTime started;
        lock (_gate)
        {
            if (!_isRecording) return null;
            _isRecording = false;
            copy = [.. _samples];
            started = _startedLocal;
            _samples.Clear();
        }

        if (copy.Count == 0) return null;

        Directory.CreateDirectory(outputDir);
        string stamp = started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string csvPath = Path.Combine(outputDir, $"osd-log-{stamp}.csv");
        string htmlPath = Path.Combine(outputDir, $"osd-log-{stamp}.html");

        WriteCsv(csvPath, copy);
        WriteHtml(htmlPath, copy, started);

        double duration = copy.Count > 1 ? copy[^1].ElapsedSec - copy[0].ElapsedSec : 0;
        return new OsdExportResult(csvPath, htmlPath, copy.Count, Math.Max(0, duration));
    }

    public static string ModeToChinese(OsdDecodeMode mode) => mode switch
    {
        OsdDecodeMode.HardwareDecode => "硬件解码",
        OsdDecodeMode.HardwareEncode => "硬件编码",
        OsdDecodeMode.HardwareCodecBoth => "硬件编解码",
        OsdDecodeMode.SoftwareDecode => "CPU 软解",
        OsdDecodeMode.GpuRender3D => "GPU 3D/渲染",
        _ => "空闲待机"
    };

    private static void WriteCsv(string path, List<OsdRecordedSample> samples)
    {
        var sb = new StringBuilder();
        sb.AppendLine(LocalText.T("时间戳,已录制(s),状态,活跃硬件,GPU名称,GPU功耗(W),CPU名称,CPU封装功耗(W),硬解占用(%),硬编占用(%),3D渲染占用(%),活跃进程,媒体类型,来源/播放器,视频编码,分辨率与帧率,标题/文件名"));

        foreach (var s in samples)
        {
            sb.Append(Csv(s.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))).Append(',')
              .Append(s.ElapsedSec.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(Csv(LocalText.T(ModeToChinese(s.Mode)))).Append(',')
              .Append(Csv(LocalText.T(s.ActiveHardware))).Append(',')
              .Append(Csv(s.GpuName)).Append(',')
              .Append(s.GpuPowerWatts.HasValue ? s.GpuPowerWatts.Value.ToString("0.00", CultureInfo.InvariantCulture) : "").Append(',')
              .Append(Csv(s.CpuName)).Append(',')
              .Append(s.CpuPowerWatts.HasValue ? s.CpuPowerWatts.Value.ToString("0.00", CultureInfo.InvariantCulture) : "").Append(',')
              .Append(s.DecodePercent.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.EncodePercent.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Render3DPercent.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
              .Append(Csv(LocalText.T(s.ActiveProcess))).Append(',')
              .Append(Csv(LocalText.T(s.MediaType))).Append(',')
              .Append(Csv(LocalText.T(s.MediaSource))).Append(',')
              .Append(Csv(LocalText.T(s.MediaCodec))).Append(',')
              .Append(Csv(s.MediaResolutionFps)).Append(',')
              .Append(Csv(s.MediaTitle)).AppendLine();
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static void WriteHtml(string path, List<OsdRecordedSample> samples, DateTime started)
    {
        var gpuPowers = samples.Where(s => s.GpuPowerWatts.HasValue).Select(s => s.GpuPowerWatts!.Value).ToList();
        var cpuPowers = samples.Where(s => s.CpuPowerWatts.HasValue).Select(s => s.CpuPowerWatts!.Value).ToList();

        double duration = samples.Count > 1 ? Math.Max(0.1, samples[^1].ElapsedSec - samples[0].ElapsedSec) : 0;
        double avgDec = samples.Average(s => s.DecodePercent);
        double avgEnc = samples.Average(s => s.EncodePercent);
        double avg3d = samples.Average(s => s.Render3DPercent);

        string gpuSummary = gpuPowers.Count > 0
            ? $"{gpuPowers.Average():0.1} W <small>(峰值 {gpuPowers.Max():0.1} W)</small>"
            : "N/A";
        string cpuSummary = cpuPowers.Count > 0
            ? $"{cpuPowers.Average():0.1} W <small>(峰值 {cpuPowers.Max():0.1} W)</small>"
            : "N/A";

        var modeCounts = samples.GroupBy(s => s.Mode)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{ModeToChinese(g.Key)} {g.Count() * 100.0 / samples.Count:0.#}%");
        string modeDist = string.Join(" · ", modeCounts);

        string powerSvg = BuildPowerChartSvg(samples);
        string utilSvg = BuildUtilChartSvg(samples);

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine($"<title>编解码功耗与状态记录 - {started:yyyy-MM-dd HH:mm:ss}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:'Microsoft YaHei UI','Segoe UI',sans-serif;background:#0d1117;color:#e6edf3;margin:0;padding:24px;}");
        sb.AppendLine(".wrap{max-width:1180px;margin:0 auto;} h1{font-size:20px;margin:0 0 6px;} .sub{color:#8b949e;font-size:13px;margin-bottom:18px;}");
        sb.AppendLine(".cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(200px,1fr));gap:12px;margin-bottom:20px;}");
        sb.AppendLine(".card{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:12px 14px;}");
        sb.AppendLine(".card .k{color:#8b949e;font-size:12px;} .card .v{font-size:20px;font-weight:700;margin-top:4px;font-family:Consolas,monospace;}");
        sb.AppendLine(".card .v small{font-size:12px;font-weight:400;color:#8b949e;}");
        sb.AppendLine(".panel{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:14px;margin-bottom:18px;}");
        sb.AppendLine(".panel h2{font-size:15px;margin:0 0 10px;display:flex;justify-content:space-between;align-items:center;}");
        sb.AppendLine(".legend{font-size:12px;font-weight:400;color:#8b949e;} .dot{display:inline-block;width:10px;height:10px;border-radius:50%;margin:0 4px 0 12px;vertical-align:middle;}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;font-size:12px;} th,td{padding:6px 8px;border-bottom:1px solid #21262d;text-align:left;white-space:nowrap;}");
        sb.AppendLine("th{color:#8b949e;background:#0d1117;position:sticky;top:0;} .tbl-wrap{max-height:420px;overflow:auto;}");
        sb.AppendLine("</style></head><body><div class=\"wrap\">");
        sb.AppendLine($"<h1>GPU / CPU 编解码功耗与状态录制报告</h1>");
        sb.AppendLine($"<div class=\"sub\">开始时间：{started:yyyy-MM-dd HH:mm:ss} · 录制时长：{duration:0.1} 秒 · 采样点数：{samples.Count} · 状态分布：{Html(modeDist)}</div>");

        sb.AppendLine("<div class=\"cards\">");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">GPU 平均功耗</div><div class=\"v\" style=\"color:#f59e0b\">{gpuSummary}</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">CPU 封装平均功耗</div><div class=\"v\" style=\"color:#38bdf8\">{cpuSummary}</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">平均硬解 / 硬编占用</div><div class=\"v\" style=\"color:#34d399\">{avgDec:0.1}% <small>/ {avgEnc:0.1}%</small></div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">平均 3D 渲染占用</div><div class=\"v\" style=\"color:#c084fc\">{avg3d:0.1}%</div></div>");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"panel\"><h2><span>功耗时间轴 (W)</span><span class=\"legend\"><span class=\"dot\" style=\"background:#f59e0b\"></span>GPU 功耗<span class=\"dot\" style=\"background:#38bdf8\"></span>CPU 封装功耗</span></h2>");
        sb.AppendLine(powerSvg);
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"panel\"><h2><span>编解码与 3D 引擎占用率 (%)</span><span class=\"legend\"><span class=\"dot\" style=\"background:#38bdf8\"></span>硬解<span class=\"dot\" style=\"background:#34d399\"></span>硬编<span class=\"dot\" style=\"background:#c084fc\"></span>3D渲染</span></h2>");
        sb.AppendLine(utilSvg);
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"panel\"><h2>明细采样记录</h2><div class=\"tbl-wrap\"><table><thead><tr>");
        sb.AppendLine("<th>时间</th><th>秒</th><th>状态</th><th>活跃硬件</th><th>GPU(W)</th><th>CPU(W)</th><th>硬解%</th><th>硬编%</th><th>3D%</th><th>视频编码</th><th>分辨率/帧率</th><th>标题/进程</th>");
        sb.AppendLine("</tr></thead><tbody>");
        int step = Math.Max(1, samples.Count / 1500);
        sb = new StringBuilder(LocalText.T(sb.ToString()).Replace("lang=\"zh-CN\"", $"lang=\"{LocalText.Code}\""));
        for (int i = 0; i < samples.Count; i += step)
        {
            var s = samples[i];
            string gpuW = s.GpuPowerWatts.HasValue ? s.GpuPowerWatts.Value.ToString("0.1", CultureInfo.InvariantCulture) : "—";
            string cpuW = s.CpuPowerWatts.HasValue ? s.CpuPowerWatts.Value.ToString("0.1", CultureInfo.InvariantCulture) : "—";
            string titleOrProc = !string.IsNullOrEmpty(s.MediaTitle) ? s.MediaTitle : LocalText.T(s.ActiveProcess);
            sb.Append("<tr>")
              .Append($"<td>{s.TimestampLocal:HH:mm:ss}</td>")
              .Append($"<td>{s.ElapsedSec:0.1}</td>")
              .Append($"<td>{Html(LocalText.T(ModeToChinese(s.Mode)))}</td>")
              .Append($"<td>{Html(LocalText.T(s.ActiveHardware))}</td>")
              .Append($"<td>{gpuW}</td>")
              .Append($"<td>{cpuW}</td>")
              .Append($"<td>{s.DecodePercent:0.#}</td>")
              .Append($"<td>{s.EncodePercent:0.#}</td>")
              .Append($"<td>{s.Render3DPercent:0.#}</td>")
              .Append($"<td>{Html(LocalText.T(s.MediaCodec))}</td>")
              .Append($"<td>{Html(s.MediaResolutionFps)}</td>")
              .Append($"<td>{Html(titleOrProc)}</td>")
              .AppendLine("</tr>");
        }
        sb.AppendLine("</tbody></table></div></div></div></body></html>");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string BuildPowerChartSvg(List<OsdRecordedSample> samples)
    {
        double maxW = 10;
        foreach (var s in samples)
        {
            if (s.GpuPowerWatts.HasValue && s.GpuPowerWatts.Value > maxW) maxW = s.GpuPowerWatts.Value;
            if (s.CpuPowerWatts.HasValue && s.CpuPowerWatts.Value > maxW) maxW = s.CpuPowerWatts.Value;
        }
        maxW = Math.Ceiling(maxW / 10.0) * 10.0;
        return BuildLineChartSvg(samples, maxW, "W",
            (s => s.GpuPowerWatts, "#f59e0b"),
            (s => s.CpuPowerWatts, "#38bdf8"));
    }

    private static string BuildUtilChartSvg(List<OsdRecordedSample> samples)
    {
        return BuildLineChartSvg(samples, 100.0, "%",
            (s => s.DecodePercent, "#38bdf8"),
            (s => s.EncodePercent, "#34d399"),
            (s => s.Render3DPercent, "#c084fc"));
    }

    private static string BuildLineChartSvg(
        List<OsdRecordedSample> samples,
        double maxY,
        string unit,
        params (Func<OsdRecordedSample, double?> Selector, string Color)[] series)
    {
        const double W = 1120, H = 220, padL = 52, padR = 16, padT = 14, padB = 26;
        double plotW = W - padL - padR;
        double plotH = H - padT - padB;
        double minT = samples[0].ElapsedSec;
        double spanT = Math.Max(1.0, samples[^1].ElapsedSec - minT);

        var sb = new StringBuilder();
        sb.AppendLine($"<svg viewBox=\"0 0 {W} {H}\" style=\"width:100%;height:auto;display:block;\">");

        // Horizontal gridlines
        for (int g = 0; g <= 4; g++)
        {
            double frac = g / 4.0;
            double y = padT + plotH * (1.0 - frac);
            double val = maxY * frac;
            sb.AppendLine($"<line x1=\"{padL}\" y1=\"{y:0.#}\" x2=\"{W - padR}\" y2=\"{y:0.#}\" stroke=\"#21262d\" stroke-width=\"1\"/>");
            sb.AppendLine($"<text x=\"{padL - 6}\" y=\"{y + 4:0.#}\" text-anchor=\"end\" fill=\"#8b949e\" font-size=\"11\">{val:0}{unit}</text>");
        }

        // X axis labels
        for (int xTick = 0; xTick <= 4; xTick++)
        {
            double frac = xTick / 4.0;
            double x = padL + plotW * frac;
            double sec = minT + spanT * frac;
            sb.AppendLine($"<text x=\"{x:0.#}\" y=\"{H - 6}\" text-anchor=\"middle\" fill=\"#8b949e\" font-size=\"11\">{sec:0.#}s</text>");
        }

        foreach (var (selector, color) in series)
        {
            var pts = new StringBuilder();
            int count = 0;
            foreach (var s in samples)
            {
                double? v = selector(s);
                if (!v.HasValue) continue;
                double x = padL + ((s.ElapsedSec - minT) / spanT) * plotW;
                double clamped = Math.Clamp(v.Value, 0, maxY);
                double y = padT + plotH * (1.0 - clamped / maxY);
                if (count > 0) pts.Append(' ');
                pts.Append(x.ToString("0.#", CultureInfo.InvariantCulture)).Append(',').Append(y.ToString("0.#", CultureInfo.InvariantCulture));
                count++;
            }
            if (count >= 2)
            {
                sb.AppendLine($"<polyline fill=\"none\" stroke=\"{color}\" stroke-width=\"2\" points=\"{pts}\"/>");
            }
            else if (count == 1)
            {
                string[] xy = pts.ToString().Split(',');
                sb.AppendLine($"<circle cx=\"{xy[0]}\" cy=\"{xy[1]}\" r=\"3\" fill=\"{color}\"/>");
            }
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.IndexOfAny([',', '"', '\r', '\n']) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    private static string Html(string? s) => WebUtility.HtmlEncode(s ?? "");
}
