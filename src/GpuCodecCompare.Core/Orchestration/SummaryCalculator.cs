using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

public sealed record ResolutionTierSummary(
    string Resolution,
    int SupportedCount,
    int ValidCount,
    int TotalCount,
    double? GeoFps,
    double? AdjFps,
    double? EffMpix,
    double? EffBw,
    double? PeakBw);

public sealed record DirectionSummary(
    int Total,
    int Supported,
    int Valid,
    int CoreTotal,
    int CoreSupported,
    int CoreValid,
    double? CoreGeoFps,
    double? CoreAdjFps,
    string CoreText,
    double? EffMpix,
    double? PeakMpix,
    double? EffBw,
    double? PeakBw,
    string BwText,
    List<ResolutionTierSummary> Tiers,
    string TierText,
    string CompactText);

public sealed record PeakRow(string Name, string Value);

public static class SummaryCalculator
{
    public static double? GeoMean(IEnumerable<double?> values)
    {
        var pos = values.Where(v => v is > 0).Select(v => v!.Value).ToList();
        if (pos.Count == 0) return null;
        double sumLn = pos.Sum(Math.Log);
        return Math.Round(Math.Exp(sumLn / pos.Count), 1);
    }

    public static DirectionSummary SummarizeDirection(IEnumerable<BenchCellResult> dirRows)
    {
        var rows = dirRows.ToList();
        bool basic = rows.Count > 0 && rows.All(r => r.IsBasic);
        var all = rows.Where(r => r.HasVerdict).ToList();
        int total = all.Count;
        var valid = all.Where(r => r.Supported && !r.Unconfirmed && r.Fps is > 0).ToList();
        int supCount = all.Count(r => r.HardwareSupported);
        int scoredCount = valid.Count + all.Count(r => r.HardwareUnsupported);

        // 1) Core subset (1080p/4K x 4:2:0 8/10-bit)
        var coreAll = all.Where(r => r.ResolutionName is "1080p" or "4K" && r.ComboKey is "420-8" or "420-10").ToList();
        var coreValid = coreAll.Where(r => r.Supported && !r.Unconfirmed && r.Fps is > 0).ToList();
        int coreSup = coreAll.Count(r => r.HardwareSupported);
        int coreTotal = coreAll.Count;
        double? coreGeo = GeoMean(coreValid.Select(r => r.Fps));
        int coreScored = coreValid.Count + coreAll.Count(r => r.HardwareUnsupported);
        double? coreAdj = (coreScored > 0 && coreGeo.HasValue)
            ? Math.Round(coreGeo.Value * (coreValid.Count / (double)coreScored), 1)
            : null;

        string coreText = coreTotal == 0
            ? "未包含基础必测集 (1080p/4K 4:2:0 8/10-bit)"
            : coreValid.Count == 0
                ? (coreSup > 0 ? $"已通过 {coreSup}/{coreTotal}" : $"0 FPS (覆盖 0/{coreTotal})")
                : coreValid.Count == coreTotal
                    ? $"{coreGeo:0.0} FPS (覆盖 {coreValid.Count}/{coreTotal})"
                    : $"{coreAdj:0.0} FPS (覆盖 {coreValid.Count}/{coreTotal} · 支持项均值 {coreGeo:0.0} FPS)";

        // 2) Full-matrix effective bandwidth
        double sumMpix = valid.Sum(r => r.MegapixelsPerSec ?? 0);
        double sumBw = valid.Sum(r => r.WeightedBandwidthMBps ?? 0);
        double? effMpix = (scoredCount > 0 && valid.Count > 0) ? Math.Round(sumMpix / scoredCount, 1) : null;
        double? effBw = (scoredCount > 0 && valid.Count > 0) ? Math.Round(sumBw / scoredCount, 1) : null;
        double? pkMpix = valid.Count > 0 ? Math.Round(valid.Max(r => r.MegapixelsPerSec ?? 0), 1) : null;
        double? pkBw = valid.Count > 0 ? Math.Round(valid.Max(r => r.WeightedBandwidthMBps ?? 0), 1) : null;

        string bwText = effBw.HasValue
            ? $"有效加权吞吐 {effBw:0.0} MB/s (峰值 {pkBw:0.0} MB/s) · 有效像素吞吐 {effMpix:0.0} MPix/s (峰值 {pkMpix:0.0} MPix/s) · 覆盖 {supCount}/{total}"
            : total > 0 ? $"覆盖 {supCount}/{total} (无有效吞吐)" : "—";

        // 3) Per-resolution tiers
        var resNames = all.Select(r => r.ResolutionName).Where(s => !string.IsNullOrEmpty(s)).Distinct()
            .OrderBy(CodecCatalog.GetResolutionRank).ToList();
        var tiers = new List<ResolutionTierSummary>();
        var tierParts = new List<string>();

        foreach (string rn in resNames)
        {
            var rAll = all.Where(r => r.ResolutionName == rn).ToList();
            var rValid = rAll.Where(r => r.Supported && !r.Unconfirmed && r.Fps is > 0).ToList();
            int rSup = rAll.Count(r => r.HardwareSupported);
            double? rGeo = GeoMean(rValid.Select(r => r.Fps));
            int rScored = rValid.Count + rAll.Count(r => r.HardwareUnsupported);
            double? rAdj = (rScored > 0 && rGeo.HasValue) ? Math.Round(rGeo.Value * (rValid.Count / (double)rScored), 1) : null;
            double? rEffM = (rScored > 0 && rValid.Count > 0) ? Math.Round(rValid.Sum(r => r.MegapixelsPerSec ?? 0) / rScored, 1) : null;
            double? rEffB = (rScored > 0 && rValid.Count > 0) ? Math.Round(rValid.Sum(r => r.WeightedBandwidthMBps ?? 0) / rScored, 1) : null;
            double? rPkB = rValid.Count > 0 ? Math.Round(rValid.Max(r => r.WeightedBandwidthMBps ?? 0), 1) : null;

            tiers.Add(new(rn, rSup, rValid.Count, rAll.Count, rGeo, rAdj, rEffM, rEffB, rPkB));
            if (rGeo.HasValue)
            {
                tierParts.Add(rValid.Count == rAll.Count
                    ? $"{rn}: {rGeo:0.0} FPS ({rValid.Count}/{rAll.Count}, {rEffB:0.0} MB/s)"
                    : $"{rn}: 折算 {rAdj:0.0} FPS / 支持项 {rGeo:0.0} FPS ({rValid.Count}/{rAll.Count}, {rEffB:0.0} MB/s)");
            }
            else
            {
                tierParts.Add($"{rn}: 0/{rAll.Count}");
            }
        }

        string tierText = tierParts.Count > 0 ? string.Join(" | ", tierParts) : "—";
        int unconfirmed = all.Count(r => r.Unconfirmed);
        string excluded = unconfirmed > 0 ? $" · {unconfirmed} 项未确认稳定，未计入均值" : "";
        int errors = rows.Count(r => r.State == CellRunState.Error && !r.HasVerdict);
        int mismatches = rows.Count(r => r.State == CellRunState.Unsupported && r.FormatMismatch && !r.HasVerdict);
        int incomplete = rows.Count(r => !r.HasVerdict) - errors - mismatches;
        int timingFailures = rows.Count(r => r.HardwareSupported && !r.Supported);
        if (incomplete > 0) excluded += $" · {incomplete} 项未完成";
        if (errors > 0) excluded += $" · {errors} 项测试失败（能力未判定）";
        if (mismatches > 0) excluded += $" · {mismatches} 项输出规格不符（能力未判定）";
        if (timingFailures > 0) excluded += $" · {timingFailures} 项支持但测速未完成";
        string compact = basic
            ? (total == 0 ? "暂无有效判定" : valid.Count > 0 ? $"支持 {supCount}/{total} · 稳态几何平均 {GeoMean(valid.Select(r => r.Fps)):0.0} FPS" : $"支持 {supCount}/{total}") + excluded
            : (coreTotal > 0 && effBw.HasValue)
            ? $"基础必测集 {coreText} · 全矩阵有效带宽 {effBw:0.0} MB/s (峰值 {pkBw:0.0} MB/s, 覆盖 {supCount}/{total})"
            : effBw.HasValue
                ? $"全矩阵有效带宽 {effBw:0.0} MB/s (峰值 {pkBw:0.0} MB/s, 覆盖 {supCount}/{total}) · 分档 {tierText}"
                : $"覆盖 {supCount}/{total}";
        if (!basic) compact += excluded;

        return new(total, supCount, valid.Count, coreTotal, coreSup, coreValid.Count, coreGeo, coreAdj, coreText,
            effMpix, pkMpix, effBw, pkBw, bwText, tiers, tierText, compact);
    }

    public static List<PeakRow> ComputePeakRows(IEnumerable<BenchCellResult> rows)
    {
        var list = rows.ToList();
        var result = new List<PeakRow>();
        foreach (var dir in new[] { CodecDirection.Decode, CodecDirection.Encode })
        {
            string dirLabel = dir == CodecDirection.Decode ? "解码" : "编码";
            var codecs = list.Where(r => r.Direction == dir).Select(r => r.CodecKey).Distinct().ToList();
            foreach (string cd in codecs)
            {
                string title = CodecCatalog.Codecs.TryGetValue(cd, out var desc) ? desc.DisplayName : cd;
                var group = list.Where(r => r.Direction == dir && r.CodecKey == cd).ToList();
                var best = group.Where(r => r.HardwareSupported)
                    .OrderByDescending(r => CodecCatalog.GetResolutionRank(r.ResolutionName))
                    .ThenByDescending(r => r.ChromaLabel.StartsWith("4:4:4") ? 2 : r.ChromaLabel.StartsWith("4:2:2") ? 1 : 0)
                    .ThenByDescending(r => CodecCatalog.Combos.TryGetValue(r.ComboKey, out var c) ? c.BitDepth : 8)
                    .FirstOrDefault();

                result.Add(best != null
                    ? new($"{dirLabel} {title}", $"{best.ResolutionName} {best.BitLabel} {best.ChromaLabel}")
                    : new($"{dirLabel} {title}", group.Any(r => !r.HasVerdict) ? "未确认" : "无 (全部不支持)"));
            }
        }
        return result;
    }
}
