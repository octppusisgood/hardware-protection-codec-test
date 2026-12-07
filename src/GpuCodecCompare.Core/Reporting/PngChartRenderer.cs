using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Reporting;

public static class PngChartRenderer
{
    public sealed record BarItem(string Label, double Value);

    public static bool SaveHorizontalBarChart(
        string outputPath,
        string title,
        string unit,
        IReadOnlyList<BarItem> items,
        Color barColor)
    {
        if (items.Count == 0) return false;

        int width = 1040;
        int rowHeight = 28;
        int topPad = 56;
        int bottomPad = 32;
        int leftLabelWidth = 230;
        int rightValWidth = 100;
        int height = Math.Max(220, topPad + items.Count * rowHeight + bottomPad);

        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.FromArgb(255, 255, 255));

        using var titleFont = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        using var labelFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
        using var valFont = new Font("Consolas", 9.5f, FontStyle.Bold);
        using var titleBrush = new SolidBrush(Color.FromArgb(24, 34, 51));
        using var labelBrush = new SolidBrush(Color.FromArgb(55, 65, 81));
        using var gridPen = new Pen(Color.FromArgb(229, 231, 235), 1f);
        using var barBrush = new SolidBrush(barColor);

        g.DrawString(title, titleFont, titleBrush, 20, 16);

        double maxVal = Math.Max(1.0, items.Max(i => i.Value));
        int chartLeft = leftLabelWidth;
        int chartWidth = width - leftLabelWidth - rightValWidth - 20;

        // Vertical grid lines
        for (int s = 0; s <= 4; s++)
        {
            int gx = chartLeft + (int)(chartWidth * (s / 4.0));
            g.DrawLine(gridPen, gx, topPad - 6, gx, height - bottomPad);
        }

        using var labelFmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        using var valFmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            int y = topPad + i * rowHeight;
            int barW = Math.Max(2, (int)Math.Round((item.Value / maxVal) * chartWidth));

            g.DrawString(item.Label, labelFont, labelBrush, new RectangleF(10, y, leftLabelWidth - 20, rowHeight), labelFmt);

            var rect = new Rectangle(chartLeft, y + 5, barW, rowHeight - 10);
            g.FillRectangle(barBrush, rect);

            string vTxt = unit == "W" ? $"{item.Value:F1} W" : $"{item.Value:F1} {unit}";
            g.DrawString(vTxt, valFont, titleBrush, new RectangleF(chartLeft + barW + 8, y, rightValWidth + 10, rowHeight), valFmt);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        bmp.Save(outputPath, ImageFormat.Png);
        return true;
    }

    public static List<(string KindLabel, string MetricLabel, string FilePath)> RenderSuiteCharts(
        string outputDir,
        string filePrefix,
        BenchmarkSessionReport report)
    {
        var saved = new List<(string, string, string)>();
        var defs = new[]
        {
            (CodecDirection.Decode, "解码", "FPS", "FPS", Color.FromArgb(37, 99, 235), (Func<BenchCellResult, double?>)(r => r.Fps)),
            (CodecDirection.Encode, "编码", "FPS", "FPS", Color.FromArgb(16, 185, 129), (Func<BenchCellResult, double?>)(r => r.Fps)),
            (CodecDirection.Decode, "解码", "功耗", "W", Color.FromArgb(245, 158, 11), (Func<BenchCellResult, double?>)(r => r.PowerAvgW)),
            (CodecDirection.Encode, "编码", "功耗", "W", Color.FromArgb(239, 68, 68), (Func<BenchCellResult, double?>)(r => r.PowerAvgW))
        };

        foreach (var (dir, dirLabel, metric, unit, color, selector) in defs)
        {
            var items = report.Rows
                .Where(r => r.Direction == dir && r.Supported && selector(r) is > 0)
                .Select(r => new BarItem($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", selector(r)!.Value))
                .ToList();

            if (items.Count == 0) continue; // Skip empty charts (e.g. N/A power)

            string safeMetric = metric == "FPS" ? "FPS" : "Power";
            string safeDir = dir == CodecDirection.Decode ? "Decode" : "Encode";
            string file = Path.Combine(outputDir, $"{filePrefix}-{safeDir}-{safeMetric}.png");
            string title = $"{report.Target.ShortName} — {dirLabel} {metric} ({report.Options.EngineModeLabel})";
            if (SaveHorizontalBarChart(file, title, unit, items, color))
            {
                saved.Add((dirLabel, metric, file));
            }
        }
        return saved;
    }
}
