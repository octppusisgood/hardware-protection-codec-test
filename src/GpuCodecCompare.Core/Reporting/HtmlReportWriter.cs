using System.Net;
using System.Text;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;

namespace GpuCodecCompare.Core.Reporting;

public static class HtmlReportWriter
{
    public static void Write(
        string path,
        BenchmarkSessionReport report,
        byte[]? combinedChartPng,
        string? chartDownloadName = null)
    {
        var decRows = report.Rows.Where(r => r.Direction == CodecDirection.Decode).ToList();
        var encRows = report.Rows.Where(r => r.Direction == CodecDirection.Encode).ToList();
        var decSum = SummaryCalculator.SummarizeDirection(decRows);
        var encSum = SummaryCalculator.SummarizeDirection(encRows);
        var peaks = SummaryCalculator.ComputePeakRows(report.Rows);
        bool basic = report.Options.IsBasic;
        bool hasAnyPower = !basic && report.Rows.Any(r => r.PowerAvgW is > 0);
        bool hasAnyPkgPower = hasAnyPower && report.Rows.Any(r => r.PackagePowerAvgW is > 0);

        var sb = new StringBuilder(32_768);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine($"<html lang=\"{LocalText.Code}\"><head><meta charset=\"utf-8\">");
        sb.AppendLine($"<title>{E(report.Target.ShortName)} {E("— GPU 编解码全格式测试报告")}</title>");
        sb.AppendLine("""
<style>
  :root { --bg:#f8fafc; --card:#ffffff; --text:#0f172a; --muted:#475569; --border:#e2e8f0; --ok:#047857; --okbg:#ecfdf5; --no:#b91c1c; --nobg:#fef2f2; --accent:#2563eb; }
  * { box-sizing:border-box; }
  body { margin:0; padding:24px; background:var(--bg); color:var(--text); font:14px/1.55 "Microsoft YaHei UI", "Segoe UI", sans-serif; }
  .wrap { max-width:1440px; margin:0 auto; }
  h1 { margin:0 0 8px; font-size:24px; }
  h2 { margin:28px 0 12px; font-size:18px; border-left:4px solid var(--accent); padding-left:10px; }
  .section-head { display:flex; align-items:center; justify-content:space-between; gap:12px; margin:28px 0 12px; }
  .section-head h2 { margin:0; }
  .btn-dl { display:inline-block; background:var(--accent); color:#fff; text-decoration:none; font-size:13px; font-weight:600; padding:6px 14px; border-radius:6px; }
  .btn-dl:hover { background:#1d4ed8; }
  .sub { color:var(--muted); margin-bottom:18px; }
  .cards { display:grid; grid-template-columns:repeat(auto-fit, minmax(260px, 1fr)); gap:12px; margin-bottom:20px; }
  .card { background:var(--card); border:1px solid var(--border); border-radius:10px; padding:14px 16px; }
  .card .k { font-size:12px; color:var(--muted); margin-bottom:4px; }
  .card .v { font-size:15px; font-weight:600; word-break:break-word; }
  .banner { background:#fffbeb; border:1px solid #fcd34d; color:#92400e; border-radius:8px; padding:10px 14px; margin:12px 0; font-size:13px; }
  table { width:100%; border-collapse:collapse; background:var(--card); border:1px solid var(--border); border-radius:10px; overflow:hidden; margin-bottom:18px; font-size:13px; }
  th, td { padding:8px 10px; border-bottom:1px solid var(--border); text-align:left; }
  th { background:#f1f5f9; font-weight:600; white-space:nowrap; }
  tr:last-child td { border-bottom:none; }
  .ok { color:var(--ok); background:var(--okbg); font-weight:600; border-radius:4px; padding:2px 7px; display:inline-block; }
  .downgrade { color:#ffedd5; background:#994008; font-weight:600; border-radius:4px; padding:2px 7px; display:inline-block; }
  .no { color:var(--no); background:var(--nobg); font-weight:600; border-radius:4px; padding:2px 7px; display:inline-block; }
  .num { font-family:Consolas, monospace; text-align:right; white-space:nowrap; }
  .chart-card { background:#0b1120; border:1px solid #1e293b; border-radius:12px; padding:12px; text-align:center; overflow-x:auto; }
  .chart-card img { max-width:100%; height:auto; display:block; margin:0 auto; border-radius:6px; }
  .legend { color:var(--muted); font-size:12px; margin-top:8px; }
</style>
</head><body><div class="wrap">
""");

        sb.AppendLine($"<h1>{E(report.Target.ShortName)} {E("— GPU 编解码全格式测试报告")}</h1>");
        sb.AppendLine($"<div class=\"sub\">{E("生成时间")}: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss} · {E(report.OsVersion)}</div>");

        sb.AppendLine("<div class=\"cards\">");
        AppendCard(sb, "被测显卡", $"{report.Target.FullName}{(string.IsNullOrEmpty(report.Target.PciBadge) ? "" : $" ({report.Target.PciBadge})")}");
        if (!string.IsNullOrWhiteSpace(report.Target.DriverVersion))
            AppendCard(sb, "显卡驱动", report.Target.DriverVersion);
        AppendCard(sb, "测试引擎与版本", $"{report.Options.EngineModeLabel} · {report.EngineVersionInfo}");
        AppendCard(sb, "测试模式与档位", $"{report.Options.PipelineModeLabel} · {report.Options.SpeedTierLabel}{(report.Options.UniformBitrate ? " · 分辨率×色度×位深同码率对齐" : "")}");
        if (basic)
        {
            AppendCard(sb, "处理器", report.CpuModel);
            if (report.Target.DeviceIdLabel.Length > 0) AppendCard(sb, "GPU Device ID", report.Target.DeviceIdLabel);
            AppendCard(sb, "程序版本", $"v{BenchmarkSessionReport.ProgramVersion} · 构建 {BenchmarkSessionReport.BuildId}");
        }
        else AppendCard(sb, "处理器与功耗基线", $"{report.CpuModel} · {(report.IdleWatts.HasValue ? $"待机 {report.IdleWatts:F1}W ({report.PowerSourceName})" : "功耗 N/A")}");
        if (!report.Target.IsSoftware) AppendCard(sb, "编解码节点", $"{report.Target.EngineCountLabel} · {report.Target.EngineCountSource}");
        AppendCard(sb, "解码综合摘要", decSum.CompactText);
        AppendCard(sb, "编码综合摘要", encSum.CompactText);
        sb.AppendLine("</div>");

        if (!basic && !hasAnyPower && !string.IsNullOrEmpty(report.PowerUnavailableReason))
        {
            sb.AppendLine($"<div class=\"banner\">{E("功耗采样说明：")}{E(report.PowerUnavailableReason)}{E("（本次报告已自动隐藏空白功耗列与空白功耗图表）")}</div>");
        }

        // Peak support table
        sb.AppendLine(LocalText.T("<h2>各格式最高支持规格</h2><table><thead><tr><th>方向 / 格式</th><th>实测最高支持档位</th></tr></thead><tbody>"));
        foreach (var p in peaks)
        {
            sb.AppendLine($"<tr><td>{E(p.Name)}</td><td><strong>{E(p.Value)}</strong></td></tr>");
        }
        sb.AppendLine("</tbody></table>");

        // Single Merged High-Resolution Dashboard Chart (Matrix + Decode/Encode FPS + Power)
        if (combinedChartPng is { Length: > 0 })
        {
            string b64 = Convert.ToBase64String(combinedChartPng);
            string dlName = string.IsNullOrWhiteSpace(chartDownloadName)
                ? $"{CodecCatalog.GetSafeFileLabel(report.Target.ShortName)}-全格式总览大图.png"
                : chartDownloadName;
            sb.AppendLine("<div class=\"section-head\">");
            string chartTitle = basic ? "单路编解码帧率总览" : "全格式性能与功耗合并总览大图";
            sb.AppendLine($"  <h2>{E(chartTitle)}</h2>");
            sb.AppendLine($"  <a class=\"btn-dl\" download=\"{E(dlName)}\" href=\"data:image/png;base64,{b64}\">{E("下载合并大图 (PNG)")}</a>");
            sb.AppendLine("</div>");
            sb.AppendLine($"<div class=\"chart-card\"><img alt=\"{E(report.Target.ShortName + " " + chartTitle)}\" src=\"data:image/png;base64,{b64}\" /></div>");
        }

        // Native D3D11 / MF Driver Capability Table (if probed)
        if (report.NativeCapabilities.Count > 0)
        {
            sb.AppendLine(LocalText.T("<h2>Windows 原生驱动能力探针 (D3D11 Video + Media Foundation HW MFT)</h2>"));
            sb.AppendLine(LocalText.T("<table><thead><tr><th>格式</th><th>分辨率</th><th>规格</th><th>D3D11 原生硬解</th><th>D3D11 Profile</th><th>MF 硬件编码</th><th>MF 硬件编码器</th></tr></thead><tbody>"));
            foreach (var cap in report.NativeCapabilities)
            {
                string dTag = cap.ProbeSkipped ? "未检测" : cap.D3d11DecodeSupported ? "<span class=\"ok\">支持</span>" : "<span class=\"no\">不支持</span>";
                string eTag = cap.ProbeSkipped ? "未检测" : cap.MfHwEncodeSupported ? "<span class=\"ok\">支持</span>" : "<span class=\"no\">不支持</span>";
                sb.AppendLine($"<tr><td>{E(cap.CodecTitle)}</td><td>{E(cap.ResolutionName)}</td><td>{E(cap.ComboDisplay)}</td><td>{LocalText.T(dTag)}</td><td>{E(cap.D3d11ProfileName)}</td><td>{LocalText.T(eTag)}</td><td>{E(cap.MfEncoderName)}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        
        if (report.Options.StressTest)
            sb.AppendLine(LocalText.T("<div class=\"legend\">满载测试 · 联合成绩按编码 / 解码排列。* 满载未确认。平均功耗和峰值来自同一计时窗口。</div>"));
        else if (report.Options.PipelineMode == BenchPipelineMode.RealtimeCapacity)
            sb.AppendLine(LocalText.T("<div class=\"legend\">每路按目标帧率实时输入，所有路均达标才通过。≥ 表示已验证下限。功耗取复测轮次。</div>"));
        else if (basic) sb.AppendLine(LocalText.T("<div class=\"legend\">† 为到达采样上限的单路平均 FPS，尚未确认稳定，未计入稳态均值。</div>"));
        // Detailed results table
        sb.AppendLine(LocalText.T("<h2>全格式明细数据</h2>"));
        sb.AppendLine(LocalText.T("<table><thead><tr><th>方向</th><th>格式</th><th>分辨率</th><th>位深</th><th>色度</th><th>编解码器</th><th>引擎数</th><th>支持</th><th>官方标称</th>" + (basic ? "" : "<th class=\"num\">路数</th>") + "<th class=\"num\">FPS</th>" + (report.Options.PipelineMode == BenchPipelineMode.RealtimeCapacity ? "<th class=\"num\">最慢一路 FPS</th>" : "") + (basic ? "" : "<th class=\"num\">MPix/s</th><th class=\"num\">加权MB/s</th><th class=\"num\">码率(Mbps)</th><th class=\"num\">PSNR(dB)</th>")));
        if (hasAnyPower)
        {
            sb.Append(LocalText.T("<th class=\"num\">均值功耗(W)</th><th class=\"num\">净增(W)</th>"));
            if (hasAnyPkgPower) sb.Append(LocalText.T("<th class=\"num\">封装功耗(W)</th>"));
            sb.AppendLine(LocalText.T("<th class=\"num\">能效(FPS/W)</th>"));
        }
        if (report.Options.StressTest) sb.Append(LocalText.T("<th>待机 W</th><th>峰值 W</th><th>编码占用 %</th><th>解码占用 %</th>"));
        if (!basic) sb.Append(LocalText.T("<th>媒体节点占用 %</th><th>占用率来源</th><th>实际输出格式</th>"));
        if (basic) sb.Append(LocalText.T("<th>供电状态</th><th>测试开始时间</th><th>测试结束时间</th>"));
        sb.AppendLine(LocalText.T("<th>备注</th></tr></thead><tbody>"));

        foreach (var r in report.Rows)
        {
            string supTag = !r.HasVerdict && r.State != CellRunState.Error ? E(r.SupportLabel)
                : r.BelowTarget ? $"<span style=\"background:#ffda55;color:#332600;font-weight:700;padding:2px 5px\">{E(r.SingleRateLabel)}</span>"
                : r.State == CellRunState.Error
                ? $"<span style=\"color:#f59e0b;font-weight:700\">{E(r.SupportLabel)}</span>"
                : r.FormatDowngraded ? $"<span class=\"downgrade\">{E(r.SupportLabel)}</span>"
                : (r.Supported ? $"<span class=\"ok\">{E("支持")}</span>" : $"<span class=\"no\">{E(r.SupportLabel)}</span>");
            string engTag = r.Combined ? r.Target.EngineCountLabel : r.Target.IsSoftware ? "CPU" : (r.HwEngineCount > 0 ? $"×{r.HwEngineCount}" : "未知");
            string streamTag = r.StressTest ? r.StreamLabel : r.SmoothStreamCount.HasValue ? $"{r.StreamLabel} @{r.TargetStreamFps}" : "—";
            sb.Append($"<tr><td>{E(r.DirectionLabel)}</td><td>{E(r.CodecTitle)}</td><td>{E(r.ResolutionName)}</td><td>{E(r.BitLabel)}</td><td>{E(r.ChromaLabel)}</td><td>{E(r.ToolName)}</td><td class=\"num\">{E(engTag)}</td><td>{supTag}</td><td>{E(string.IsNullOrEmpty(r.OfficialStatus) ? "—" : r.OfficialStatus)}</td>");
            if (!basic) sb.Append($"<td class=\"num\">{E(streamTag)}</td>");
            sb.Append($"<td class=\"num\">{(basic && !r.HasVerdict ? "—" : r.Combined && r.FullLoad != null ? E(r.FullLoad.Rates) : Fmt(r.Fps))}{r.LoadMarker}</td>");
            if (report.Options.PipelineMode == BenchPipelineMode.RealtimeCapacity) sb.Append($"<td class=\"num\">{Fmt(r.SlowestFps, "0.00")}</td>");
            if (!basic) sb.Append($"<td class=\"num\">{Fmt(r.MegapixelsPerSec)}</td><td class=\"num\">{Fmt(r.WeightedBandwidthMBps)}</td><td class=\"num\">{Fmt(r.BitrateMbps, "0.00")}</td><td class=\"num\">{Fmt(r.PsnrDb)}</td>");
            if (hasAnyPower)
            {
                sb.Append($"<td class=\"num\">{Fmt(r.PowerAvgW)}</td><td class=\"num\">{Fmt(r.PowerNetW)}</td>");
                if (hasAnyPkgPower) sb.Append($"<td class=\"num\">{Fmt(r.PackagePowerAvgW)}</td>");
                sb.Append($"<td class=\"num\">{Fmt(r.EfficiencyFpsPerW, "0.00")}</td>");
            }
            if (report.Options.StressTest) sb.Append($"<td>{Fmt(r.PowerIdleW)}</td><td>{Fmt(r.PowerMaxW)}</td><td>{Fmt(r.EncodeUsage)}</td><td>{Fmt(r.DecodeUsage)}</td>");
            if (!basic) sb.Append($"<td>{Fmt(r.EngineUsage)}</td><td>{E(r.EngineUsageSource)}</td><td>{E(r.OutputPixelFormat)}</td>");
            string telemetry = basic ? "" : r.PowerAvgW.HasValue
                ? $" · {r.PowerSource}（{r.PowerSamples.Count} 次）" : r.PowerIssue.Length > 0 ? $" · 功耗 {r.PowerIssue}" : "";
            string rounds = !r.AllPoints.Any() ? "" :
                $"<details><summary>{E("各轮实测")}</summary>{string.Join("<br>", r.AllPoints.Select(p => E(p.Summary)))}</details>";
            if (basic)
            {
                var ctx = r.RunContext;
                sb.Append($"<td>{E(ctx?.Supply ?? "—")}</td><td>{ctx?.StartedAt:yyyy-MM-dd HH:mm:ss zzz}</td><td>{ctx?.FinishedAt:yyyy-MM-dd HH:mm:ss zzz}</td>");
            }
            sb.AppendLine($"<td>{E(basic && r.HasVerdict && r.Supported ? r.TimingDetails : r.Note + telemetry)}{rounds}</td></tr>");
        }
        sb.AppendLine("</tbody></table>");
        if (!basic) sb.AppendLine(LocalText.T("<div class=\"legend\">注：客观画质校验中 <strong>PSNR = 99.9 dB</strong> 代表与软件参考解码完全无损一致（∞ dB 的封顶展示值）；硬件解码校验采用 Fail-Closed 策略，校验失败或低于 32 dB 一律判不支持。</div>"));
        sb.AppendLine("</div></body></html>");

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static void AppendCard(StringBuilder sb, string k, string v) =>
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">{E(k)}</div><div class=\"v\">{E(v)}</div></div>");

    private static string Fmt(double? v, string fmt = "0.0") => v.HasValue ? v.Value.ToString(fmt) : "—";
    private static string E(string? s) => WebUtility.HtmlEncode(LocalText.T(s));
}
