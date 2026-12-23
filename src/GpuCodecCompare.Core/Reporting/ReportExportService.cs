using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Reporting;

public sealed record ExportedReportPaths(string OutputDirectory, string CsvPath, string HtmlPath);

public static class ReportExportService
{
    public static ExportedReportPaths ExportAll(string outputDir, BenchmarkSessionReport report)
    {
        Directory.CreateDirectory(outputDir);
        string safeGpu = CodecCatalog.GetSafeFileLabel(report.Target.ShortName);
        string engineTag = report.Options.EngineMode == BenchEngineMode.NativeD3d11Mf ? "原生引擎" : "FFmpeg";
        string stamp = report.GeneratedAt.ToString("yyyyMMdd-HHmmss");
        string prefix = LocalText.T($"{safeGpu}-{engineTag}-全格式测试-{stamp}");

        string csvPath = Path.Combine(outputDir, $"{prefix}.csv");
        string htmlPath = Path.Combine(outputDir, $"{prefix}.html");

        CsvReportWriter.Write(csvPath, report);
        byte[]? combinedChartPng = PngChartRenderer.RenderCombinedDashboardPngBytes(report);
        HtmlReportWriter.Write(htmlPath, report, combinedChartPng, $"{prefix}-全格式总览大图.png");

        return new(outputDir, csvPath, htmlPath);
    }
}
