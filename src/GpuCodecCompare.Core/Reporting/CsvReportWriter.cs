using System.Globalization;
using System.Text;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Reporting;

public static class CsvReportWriter
{
    public static void Write(string path, BenchmarkSessionReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("显卡,测试引擎,测试模式,测速档位,类型,格式,分辨率,位深,色度,编解码器,硬件引擎数,并发路数,支持,官方标称,流畅路数,基准帧率,实测帧数,实测窗口(s),FPS,像素吞吐(MPix/s),加权吞吐(MB/s),实测码率(Mbps),PSNR(dB),功耗均值(W),功耗峰值(W),待机基线(W),净增功耗(W),CPU/SoC封装功耗(W),能效(FPS/W),备注");

        string engineLabel = report.Options.EngineMode == BenchEngineMode.Ffmpeg && !string.IsNullOrWhiteSpace(report.EngineVersionInfo)
            ? $"{report.Options.EngineModeLabel} [{report.EngineVersionInfo}]"
            : report.Options.EngineModeLabel;

        foreach (var r in report.Rows)
        {
            string[] cols =
            [
                report.Target.ShortName,
                engineLabel,
                report.Options.PipelineModeLabel + (report.Options.UniformBitrate ? " · 分辨率×色度×位深同码率对齐" : ""),
                report.Options.SpeedTierLabel,
                r.DirectionLabel,
                r.CodecTitle,
                r.ResolutionName,
                r.BitLabel,
                r.ChromaLabel,
                r.ToolName,
                r.Target.IsSoftware ? "CPU" : Math.Max(1, r.HwEngineCount).ToString(CultureInfo.InvariantCulture),
                Math.Max(1, r.ConcurrentStreams).ToString(CultureInfo.InvariantCulture),
                r.SupportLabel,
                string.IsNullOrEmpty(r.OfficialStatus) ? "—" : r.OfficialStatus,
                r.SmoothStreamCount.HasValue ? r.SmoothStreamCount.Value.ToString(CultureInfo.InvariantCulture) : "",
                r.SmoothStreamCount.HasValue ? r.TargetStreamFps.ToString(CultureInfo.InvariantCulture) : "",
                r.Frames.ToString(CultureInfo.InvariantCulture),
                r.ElapsedSeconds.ToString("0.##", CultureInfo.InvariantCulture),
                Fmt(r.Fps),
                Fmt(r.MegapixelsPerSec),
                Fmt(r.WeightedBandwidthMBps),
                Fmt(r.BitrateMbps, "0.##"),
                Fmt(r.PsnrDb),
                Fmt(r.PowerAvgW),
                Fmt(r.PowerMaxW),
                Fmt(r.PowerIdleW),
                Fmt(r.PowerNetW),
                Fmt(r.PackagePowerAvgW),
                Fmt(r.EfficiencyFpsPerW, "0.##"),
                r.Note
            ];
            sb.AppendLine(string.Join(",", cols.Select(Escape)));
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string Fmt(double? v, string fmt = "0.#") =>
        v.HasValue ? v.Value.ToString(fmt, CultureInfo.InvariantCulture) : "";

    private static string Escape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }
}
