using System.Globalization;
using System.Text;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Reporting;

public static class CsvReportWriter
{
    public static void Write(string path, BenchmarkSessionReport report)
    {
        var sb = new StringBuilder();
        if (report.Options.IsBasic)
        {
            sb.AppendLine("显卡,测试引擎,测试模式,测速档位,类型,格式,分辨率,位深,色度,编解码器,支持,FPS,实测帧数,实测窗口(s),备注,驱动版本,引擎版本,启动及预热(s),采样判定,有效分批数,重新计时次数,排除时长(s),采样合计(s),采样波动CV(%),输出像素格式,数据路径,PSNR(dB),计入稳态汇总,GPU完整型号,GPU Device ID,CPU型号,操作系统版本,程序版本,构建编号,供电状态,测试开始时间,测试结束时间,报告生成时间,硬解节点数,硬编节点数,节点检测来源,测试结果,判定依据");
            foreach (var row in report.Rows)
            {
                var timing = row.Measurement;
                var context = row.RunContext;
                bool hasResult = row.State == CellRunState.Supported && row.Supported;
                bool measured = hasResult && timing.Complete;
                string[] values = [report.Target.ShortName, report.Options.EngineModeLabel,
                    report.Options.PipelineModeLabel, report.Options.SpeedTierLabel, row.DirectionLabel,
                    row.CodecTitle, row.ResolutionName, row.BitLabel, row.ChromaLabel, row.ToolName, row.CapabilityLabel,
                    hasResult ? Fmt(row.Fps) : "", hasResult ? row.Frames.ToString(CultureInfo.InvariantCulture) : "",
                    hasResult ? Fmt(row.ElapsedSeconds, "0.##") : "",
                    row.Note, report.Target.DriverVersion, report.EngineVersionInfo,
                    Fmt(timing.WarmupSeconds, "0.000"), measured ? timing.Outcome : "",
                    measured ? timing.BatchCount.ToString(CultureInfo.InvariantCulture) : "",
                    measured ? timing.Restarts.ToString(CultureInfo.InvariantCulture) : "",
                    measured ? Fmt(timing.DiscardedSeconds, "0.000") : "",
                    measured ? Fmt(row.ElapsedSeconds + timing.DiscardedSeconds, "0.00") : "",
                    measured ? Fmt(timing.VariationPercent, "0.00") : "", row.OutputPixelFormat, row.DataPath,
                    Fmt(row.PsnrDb), measured ? (row.Unconfirmed ? "否" : "是") : "",
                    report.Target.FullName, report.Target.DeviceIdLabel, report.CpuModel, report.OsVersion,
                    BenchmarkSessionReport.ProgramVersion, BenchmarkSessionReport.BuildId, context?.Supply ?? "",
                    context?.StartedAt.ToString("O", CultureInfo.InvariantCulture) ?? "",
                    context?.FinishedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
                    report.GeneratedAt.ToString("O", CultureInfo.InvariantCulture),
                    report.Target.IsSoftware ? "" : report.Target.DecodeEngineCountLabel,
                    report.Target.IsSoftware ? "" : report.Target.EncodeEngineCountLabel, report.Target.EngineCountSource,
                    row.TestResultLabel, row.CapabilityEvidence];
                sb.AppendLine(string.Join(",", values.Select(Escape)));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return;
        }
        sb.AppendLine("显卡,测试引擎,测试模式,测速档位,类型,格式,分辨率,位深,色度,编解码器,硬件引擎数,负载测试并发路数,支持,官方标称,最大达标路数,基准帧率,实测帧数,实测窗口(s),FPS,像素吞吐(MPix/s),加权吞吐(MB/s),实测码率(Mbps),PSNR(dB),功耗均值(W),功耗峰值(W),待机基线(W),净增功耗(W),CPU/SoC封装功耗(W),能效(FPS/W),路数性质,所选轮最慢路FPS,同类引擎最低占用均值(%),功耗来源,有效功耗采样数,功耗状态,逐路测试,负载测试,备注,显卡全名,设备与显存,驱动版本,处理器,操作系统,引擎版本,满载判定,编码FPS,解码FPS,编码并发,解码并发,编码占用(%),解码占用(%),编码保持率(%),解码保持率(%),硬解节点数,硬编节点数,节点检测来源,占用率来源,同类节点占用率已确认,输出像素格式,测试结果,判定依据");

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
                r.Combined ? r.Target.EngineCountLabel : r.Target.IsSoftware ? "CPU" : (r.HwEngineCount > 0 ? r.HwEngineCount.ToString(CultureInfo.InvariantCulture) : "未知"),
                r.IsBasic || r.Combined ? "" : Math.Max(1, r.ConcurrentStreams).ToString(CultureInfo.InvariantCulture),
                r.CapabilityLabel,
                string.IsNullOrEmpty(r.OfficialStatus) ? "—" : r.OfficialStatus,
                !r.BelowTarget && r.SmoothStreamCount.HasValue ? r.SmoothStreamCount.Value.ToString(CultureInfo.InvariantCulture) : "",
                r.SmoothStreamCount.HasValue ? r.TargetStreamFps.ToString(CultureInfo.InvariantCulture) : "",
                r.Frames.ToString(CultureInfo.InvariantCulture),
                r.ElapsedSeconds.ToString("0.##", CultureInfo.InvariantCulture),
                Fmt(r.Fps),
                Fmt(r.MegapixelsPerSec),
                Fmt(r.WeightedBandwidthMBps),
                Fmt(r.BitrateMbps, "0.##"),
                Fmt(r.PsnrDb),
                Fmt(r.PowerAvgW, "0.##"),
                Fmt(r.PowerMaxW),
                Fmt(r.PowerIdleW),
                Fmt(r.PowerNetW),
                Fmt(r.PackagePowerAvgW),
                Fmt(r.EfficiencyFpsPerW, "0.##"),
                r.SmoothStreamCount == null ? "" : r.CapacityPoints.Count == 0 ? "估算" : r.IsStreamLowerBound ? "实测下限" : "实测",
                Fmt(r.SlowestFps, "0.##"),
                Fmt(r.EngineUsage),
                r.PowerSource,
                r.PowerSamples.Count.ToString(CultureInfo.InvariantCulture),
                r.PowerIssue,
                string.Join(" / ", r.CapacityPoints.Select(p => p.Summary)),
                string.Join(" / ", r.LoadPoints.Select(p => p.Summary)),
                r.Note,
                r.Target.FullName, r.Target.PciBadge, r.Target.DriverVersion,
                report.CpuModel, report.OsVersion, report.EngineVersionInfo,
                r.FullLoad?.Status ?? "", Fmt(r.FullLoad?.EncodeFps), Fmt(r.FullLoad?.DecodeFps),
                r.FullLoad?.EncodeStreams.ToString() ?? "", r.FullLoad?.DecodeStreams.ToString() ?? "",
                Fmt(r.EncodeUsage), Fmt(r.DecodeUsage), Fmt(r.FullLoad?.EncodeRetention), Fmt(r.FullLoad?.DecodeRetention),
                r.Target.IsSoftware ? "" : r.Target.DecodeEngineCountLabel,
                r.Target.IsSoftware ? "" : r.Target.EncodeEngineCountLabel, r.Target.EngineCountSource,
                r.EngineUsageSource, r.EngineUsage.HasValue ? (r.EngineUsageVerified ? "是" : "否") : "", r.OutputPixelFormat,
                r.TestResultLabel, r.CapabilityEvidence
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
