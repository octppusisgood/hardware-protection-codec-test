using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Reporting;

public sealed record ExportedReportPaths(string OutputDirectory, string CsvPath, string HtmlPath, string XlsxPath, List<string> PngPaths);

public static class ReportExportService
{
    public static ExportedReportPaths ExportAll(string outputDir, BenchmarkSessionReport report)
    {
        Directory.CreateDirectory(outputDir);
        string safeGpu = CodecCatalog.GetSafeFileLabel(report.Target.ShortName);
        string engineTag = report.Options.EngineMode == BenchEngineMode.NativeD3d11Mf ? "原生引擎" : "FFmpeg";
        string stamp = report.GeneratedAt.ToString("yyyyMMdd-HHmmss");
        string prefix = $"{safeGpu}-{engineTag}-全格式测试-{stamp}";

        string csvPath = Path.Combine(outputDir, $"{prefix}.csv");
        string htmlPath = Path.Combine(outputDir, $"{prefix}.html");
        string xlsxPath = Path.Combine(outputDir, $"{prefix}.xlsx");

        CsvReportWriter.Write(csvPath, report);
        var charts = PngChartRenderer.RenderSuiteCharts(outputDir, prefix, report);
        HtmlReportWriter.Write(htmlPath, report, charts);
        XlsxReportWriter.Write(xlsxPath, report);

        return new(outputDir, csvPath, htmlPath, xlsxPath, charts.Select(c => c.FilePath).ToList());
    }
}
