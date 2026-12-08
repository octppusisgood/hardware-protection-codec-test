using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;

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
        bmp.SetResolution(96f, 96f);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.FromArgb(255, 255, 255));

        using var titleFont = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var valFont = new Font("Consolas", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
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

    public static bool SaveMatrixTableImage(string outputPath, BenchmarkSessionReport report)
    {
        using var bmp = RenderMatrixTableBitmap(report, minWidth: 1180);
        if (bmp == null) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        bmp.Save(outputPath, ImageFormat.Png);
        return true;
    }

    /// <summary>
    /// 将全格式结果矩阵图 + 解码/编码 FPS 柱状图 + 解码/编码功耗柱状图合并为一张统一深色风格总览大图 (PNG 字节流)，不落盘散落 PNG。
    /// </summary>
    public static byte[]? RenderCombinedDashboardPngBytes(BenchmarkSessionReport report)
    {
        using var matrixBmp = RenderMatrixTableBitmap(report, minWidth: 1360);
        if (matrixBmp == null) return null;

        var decFps = BuildBarItems(report, CodecDirection.Decode, r => r.Fps);
        var encFps = BuildBarItems(report, CodecDirection.Encode, r => r.Fps);
        var decPwr = BuildBarItems(report, CodecDirection.Decode, r => r.PowerAvgW);
        var encPwr = BuildBarItems(report, CodecDirection.Encode, r => r.PowerAvgW);

        var rows = new List<List<(string Title, string Unit, Color Color, List<BarItem> Items)>>();

        var fpsRow = new List<(string, string, Color, List<BarItem>)>();
        if (decFps.Count > 0) fpsRow.Add(("解码吞吐帧率 (FPS)", "FPS", Color.FromArgb(56, 189, 248), decFps));
        if (encFps.Count > 0) fpsRow.Add(("编码吞吐帧率 (FPS)", "FPS", Color.FromArgb(52, 211, 153), encFps));
        if (fpsRow.Count > 0) rows.Add(fpsRow);

        var pwrRow = new List<(string, string, Color, List<BarItem>)>();
        if (decPwr.Count > 0) pwrRow.Add(("解码平均功耗 (W)", "W", Color.FromArgb(245, 158, 11), decPwr));
        if (encPwr.Count > 0) pwrRow.Add(("编码平均功耗 (W)", "W", Color.FromArgb(248, 113, 113), encPwr));
        if (pwrRow.Count > 0) rows.Add(pwrRow);

        int outerPad = 24;
        int sectionGap = 18;
        int colGap = 18;
        int totalWidth = matrixBmp.Width;

        var rowHeights = new List<int>();
        foreach (var row in rows)
        {
            int maxItems = row.Max(p => p.Items.Count);
            int h = Math.Max(180, 56 + maxItems * 26 + 20);
            rowHeights.Add(h);
        }

        int extraH = rows.Count == 0 ? 0 : rowHeights.Sum() + rows.Count * sectionGap + outerPad;
        int totalHeight = matrixBmp.Height + extraH;

        using var canvas = new Bitmap(totalWidth, totalHeight, PixelFormat.Format32bppArgb);
        canvas.SetResolution(96f, 96f);
        using var g = Graphics.FromImage(canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.FromArgb(11, 17, 32)); // #0B1120

        // 1. Top: Full 2D Matrix Table
        g.DrawImageUnscaled(matrixBmp, 0, 0);

        // 2. Bottom: Unified Bar Chart Rows (FPS row + optional Power row)
        int curY = matrixBmp.Height;
        int innerW = totalWidth - outerPad * 2;
        for (int ri = 0; ri < rows.Count; ri++)
        {
            var row = rows[ri];
            int panelH = rowHeights[ri];
            int count = row.Count;
            int panelW = count == 1 ? innerW : (innerW - colGap * (count - 1)) / count;

            for (int ci = 0; ci < count; ci++)
            {
                int px = outerPad + ci * (panelW + colGap);
                var p = row[ci];
                DrawDarkBarPanel(g, new Rectangle(px, curY, panelW, panelH), p.Title, p.Unit, p.Items, p.Color);
            }
            curY += panelH + sectionGap;
        }

        using var ms = new MemoryStream();
        canvas.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static List<BarItem> BuildBarItems(
        BenchmarkSessionReport report,
        CodecDirection dir,
        Func<BenchCellResult, double?> selector)
    {
        return report.Rows
            .Where(r => r.Direction == dir && r.Supported && selector(r) is > 0)
            .Select(r => new BarItem($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", selector(r)!.Value))
            .ToList();
    }

    private static void DrawDarkBarPanel(
        Graphics g,
        Rectangle bounds,
        string title,
        string unit,
        IReadOnlyList<BarItem> items,
        Color barColor)
    {
        using var cardBg = new SolidBrush(Color.FromArgb(17, 24, 39));        // #111827
        using var borderPen = new Pen(Color.FromArgb(51, 65, 85), 1.2f);      // #334155
        using var gridPen = new Pen(Color.FromArgb(30, 41, 59), 1f);          // #1E293B
        using var titleFont = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var valFont = new Font("Consolas", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var titleBrush = new SolidBrush(Color.FromArgb(248, 250, 252)); // #F8FAFC
        using var labelBrush = new SolidBrush(Color.FromArgb(203, 213, 225)); // #CBD5E1
        using var valBrush = new SolidBrush(Color.FromArgb(241, 245, 249));   // #F1F5F9
        using var barBrush = new SolidBrush(barColor);
        using var barTrackBrush = new SolidBrush(Color.FromArgb(26, 36, 56));
        using var accentBrush = new SolidBrush(barColor);

        g.FillRectangle(cardBg, bounds);
        g.DrawRectangle(borderPen, bounds);

        // Panel title with colored left accent pill
        g.FillRectangle(accentBrush, bounds.X + 14, bounds.Y + 16, 4, 18);
        g.DrawString(title, titleFont, titleBrush, bounds.X + 24, bounds.Y + 14);

        int topPad = 48;
        int rowHeight = 26;
        int leftLabelW = Math.Min(215, Math.Max(165, bounds.Width / 3));
        int rightValW = 92;
        int chartLeft = bounds.X + leftLabelW;
        int chartW = Math.Max(80, bounds.Width - leftLabelW - rightValW - 18);
        int chartBottom = bounds.Y + topPad + items.Count * rowHeight;

        for (int s = 0; s <= 4; s++)
        {
            int gx = chartLeft + (int)Math.Round(chartW * (s / 4.0));
            g.DrawLine(gridPen, gx, bounds.Y + topPad - 4, gx, chartBottom);
        }

        double maxVal = Math.Max(1.0, items.Max(i => i.Value));
        using var labelFmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        using var valFmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            int y = bounds.Y + topPad + i * rowHeight;
            int barW = Math.Max(3, (int)Math.Round((item.Value / maxVal) * chartW));

            g.DrawString(item.Label, labelFont, labelBrush, new RectangleF(bounds.X + 8, y, leftLabelW - 18, rowHeight), labelFmt);
            g.FillRectangle(barTrackBrush, chartLeft, y + 6, chartW, rowHeight - 12);
            g.FillRectangle(barBrush, chartLeft, y + 6, barW, rowHeight - 12);

            string vTxt = unit == "W" ? $"{item.Value:F1} W" : $"{item.Value:F1} {unit}";
            g.DrawString(vTxt, valFont, valBrush, new RectangleF(chartLeft + barW + 8, y, rightValW, rowHeight), valFmt);
        }
    }

    private static Bitmap? RenderMatrixTableBitmap(BenchmarkSessionReport report, int minWidth)
    {
        if (report.Rows.Count == 0) return null;

        // Preserve exact display order of directions, codecs, resolutions, and combos
        var dirs = new List<CodecDirection>();
        if (report.Rows.Any(r => r.Direction == CodecDirection.Decode)) dirs.Add(CodecDirection.Decode);
        if (report.Rows.Any(r => r.Direction == CodecDirection.Encode)) dirs.Add(CodecDirection.Encode);

        var codecs = report.Options.Codecs.Count > 0
            ? report.Options.Codecs.Where(c => report.Rows.Any(r => r.CodecKey == c)).ToList()
            : report.Rows.Select(r => r.CodecKey).Distinct().ToList();
        var resolutions = report.Options.Resolutions.Count > 0
            ? report.Options.Resolutions.Where(res => report.Rows.Any(r => r.ResolutionName == res)).ToList()
            : report.Rows.Select(r => r.ResolutionName).Distinct().ToList();
        var combos = report.Options.Combos.Count > 0
            ? report.Options.Combos.Where(cb => report.Rows.Any(r => r.ComboKey == cb)).ToList()
            : report.Rows.Select(r => r.ComboKey).Distinct().ToList();

        if (dirs.Count == 0 || codecs.Count == 0 || resolutions.Count == 0 || combos.Count == 0)
            return null;

        var rowSpecs = new List<(CodecDirection Dir, string CodecKey, string RowLabel)>();
        foreach (var d in dirs)
        {
            string dLabel = d == CodecDirection.Decode ? "解码" : "编码";
            foreach (var c in codecs)
            {
                string title = CodecCatalog.Codecs.TryGetValue(c, out var desc) ? desc.DisplayName : c;
                rowSpecs.Add((d, c, $"{title} {dLabel}"));
            }
        }

        var colSpecs = new List<(string Res, string Combo)>();
        foreach (var res in resolutions)
        {
            foreach (var cb in combos)
                colSpecs.Add((res, cb));
        }

        var cellLookup = new Dictionary<string, BenchCellResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in report.Rows)
            cellLookup[$"{r.Direction}|{r.CodecKey}|{r.ResolutionName}|{r.ComboKey}"] = r;

        var decSum = SummaryCalculator.SummarizeDirection(report.Rows.Where(r => r.Direction == CodecDirection.Decode));
        var encSum = SummaryCalculator.SummarizeDirection(report.Rows.Where(r => r.Direction == CodecDirection.Encode));

        int outerPad = 24;
        int headerAreaH = 114;
        int leftColW = 156;
        int cellW = colSpecs.Count <= 12 ? 96 : 84;
        int groupHdrH = 30;
        int subHdrH = 28;
        int rowH = 46;
        int footerH = 44;

        int tableW = leftColW + colSpecs.Count * cellW;
        int width = Math.Max(minWidth, tableW + outerPad * 2);
        // If table is narrower than min width, distribute extra space cleanly into cells
        if (tableW + outerPad * 2 < width && colSpecs.Count > 0)
        {
            cellW = (width - outerPad * 2 - leftColW) / colSpecs.Count;
            tableW = leftColW + colSpecs.Count * cellW;
            width = tableW + outerPad * 2;
        }
        int tableH = groupHdrH + subHdrH + rowSpecs.Count * rowH;
        int height = outerPad + headerAreaH + tableH + footerH + outerPad;

        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        bmp.SetResolution(96f, 96f);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.FromArgb(11, 17, 32)); // #0B1120

        // Use GraphicsUnit.Pixel + 96 DPI bitmap so Windows HiDPI scaling (150%/200%) never inflates fonts
        using var titleFont = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var subFont = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var summaryFont = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var grpHdrFont = new Font("Microsoft YaHei UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var subHdrFont = new Font("Consolas", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var rowHdrFont = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fpsFont = new Font("Consolas", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var unitFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var statusFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var footerFont = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);

        using var textPrimary = new SolidBrush(Color.FromArgb(248, 250, 252));
        using var textSecondary = new SolidBrush(Color.FromArgb(148, 163, 184));
        using var textMuted = new SolidBrush(Color.FromArgb(100, 116, 139));
        using var decAccent = new SolidBrush(Color.FromArgb(56, 189, 248));
        using var encAccent = new SolidBrush(Color.FromArgb(52, 211, 153));

        using var supBg = new SolidBrush(Color.FromArgb(14, 52, 37));
        using var supFg = new SolidBrush(Color.FromArgb(74, 222, 128));
        using var supUnitFg = new SolidBrush(Color.FromArgb(134, 239, 172));
        using var unsupBg = new SolidBrush(Color.FromArgb(56, 21, 33));
        using var unsupFg = new SolidBrush(Color.FromArgb(248, 113, 113));
        using var errBg = new SolidBrush(Color.FromArgb(46, 34, 16));
        using var errFg = new SolidBrush(Color.FromArgb(251, 191, 36));
        using var pendBg = new SolidBrush(Color.FromArgb(22, 32, 50));

        using var cardBg = new SolidBrush(Color.FromArgb(17, 24, 39));
        using var hdrBgA = new SolidBrush(Color.FromArgb(30, 41, 59));
        using var hdrBgB = new SolidBrush(Color.FromArgb(23, 37, 68));
        using var subHdrBg = new SolidBrush(Color.FromArgb(20, 29, 47));
        using var rowHdrBg = new SolidBrush(Color.FromArgb(24, 34, 52));
        using var gridPen = new Pen(Color.FromArgb(38, 51, 74), 1f);
        using var sepPen = new Pen(Color.FromArgb(71, 85, 105), 2f);
        using var errBorderPen = new Pen(Color.FromArgb(217, 119, 6), 1.2f);
        using var outerBorderPen = new Pen(Color.FromArgb(51, 65, 85), 1.5f);

        using var centerFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using var leftMidFmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        using var rightMidFmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };

        // Header Block
        int hx = outerPad;
        int hy = outerPad;
        string titleText = $"{report.Target.FullName} — GPU 编解码全格式评测矩阵";
        g.DrawString(titleText, titleFont, textPrimary, new RectangleF(hx, hy, tableW, 28), leftMidFmt);

        string modeShort = report.Options.PipelineMode == BenchPipelineMode.GpuOnly ? "纯显卡性能 (显存零拷贝)" : "平台综合 (内存回传/喂帧)";
        string metaText = $"引擎: {report.Options.EngineModeLabel}   |   模式: {modeShort}   |   时间: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss}";
        g.DrawString(metaText, subFont, textSecondary, new RectangleF(hx, hy + 34, tableW, 20), leftMidFmt);

        string decLine = $"解码汇总: {decSum.CompactText}";
        string encLine = $"编码汇总: {encSum.CompactText}";
        g.DrawString(decLine, summaryFont, decAccent, new RectangleF(hx, hy + 60, tableW, 20), leftMidFmt);
        g.DrawString(encLine, summaryFont, encAccent, new RectangleF(hx, hy + 82, tableW, 20), leftMidFmt);

        // Table origin
        int tx = outerPad;
        int ty = outerPad + headerAreaH;
        g.FillRectangle(cardBg, tx, ty, tableW, tableH);

        // Top-left corner header
        g.FillRectangle(hdrBgA, tx, ty, leftColW, groupHdrH + subHdrH);
        g.DrawString("格式 / 分辨率·规格", grpHdrFont, textPrimary, new RectangleF(tx + 8, ty, leftColW - 12, groupHdrH + subHdrH), leftMidFmt);
        g.DrawRectangle(gridPen, tx, ty, leftColW, groupHdrH + subHdrH);

        // Resolution group headers + Combo sub-headers
        int colIdx = 0;
        for (int ri = 0; ri < resolutions.Count; ri++)
        {
            string res = resolutions[ri];
            int gx = tx + leftColW + colIdx * cellW;
            int gw = combos.Count * cellW;
            g.FillRectangle((ri % 2 == 0) ? hdrBgB : hdrBgA, gx, ty, gw, groupHdrH);
            g.DrawString(res, grpHdrFont, textPrimary, new RectangleF(gx, ty, gw, groupHdrH), centerFmt);
            g.DrawRectangle(gridPen, gx, ty, gw, groupHdrH);

            for (int ci = 0; ci < combos.Count; ci++)
            {
                int cx = tx + leftColW + (colIdx + ci) * cellW;
                int cy = ty + groupHdrH;
                g.FillRectangle(subHdrBg, cx, cy, cellW, subHdrH);
                g.DrawString(combos[ci], subHdrFont, textSecondary, new RectangleF(cx, cy, cellW, subHdrH), centerFmt);
                g.DrawRectangle(gridPen, cx, cy, cellW, subHdrH);
            }
            colIdx += combos.Count;
        }

        // Data rows
        int firstEncodeRow = -1;
        for (int rIdx = 0; rIdx < rowSpecs.Count; rIdx++)
        {
            var (dir, codecKey, rowLabel) = rowSpecs[rIdx];
            if (dir == CodecDirection.Encode && firstEncodeRow < 0) firstEncodeRow = rIdx;
            int ry = ty + groupHdrH + subHdrH + rIdx * rowH;

            g.FillRectangle(rowHdrBg, tx, ry, leftColW, rowH);
            g.DrawString(rowLabel, rowHdrFont, dir == CodecDirection.Decode ? decAccent : encAccent,
                new RectangleF(tx + 10, ry, leftColW - 14, rowH), leftMidFmt);
            g.DrawRectangle(gridPen, tx, ry, leftColW, rowH);

            for (int cIdx = 0; cIdx < colSpecs.Count; cIdx++)
            {
                var (res, cb) = colSpecs[cIdx];
                int cx = tx + leftColW + cIdx * cellW;
                var cellRect = new Rectangle(cx + 1, ry + 1, cellW - 2, rowH - 2);
                cellLookup.TryGetValue($"{dir}|{codecKey}|{res}|{cb}", out var cell);

                if (cell == null || cell.State == CellRunState.Pending || cell.State == CellRunState.Skipped)
                {
                    g.FillRectangle(pendBg, cellRect);
                    g.DrawString("未测", statusFont, textMuted, cellRect, centerFmt);
                }
                else if (cell.State == CellRunState.Error)
                {
                    g.FillRectangle(errBg, cellRect);
                    g.DrawRectangle(errBorderPen, cellRect);
                    g.DrawString("异常", statusFont, errFg, cellRect, centerFmt);
                }
                else if (cell.Supported)
                {
                    g.FillRectangle(supBg, cellRect);
                    if (cell.Fps is > 0)
                    {
                        g.DrawString($"{cell.Fps:F1}", fpsFont, supFg,
                            new RectangleF(cx + 1, ry + 5, cellW - 2, 20), centerFmt);
                        string sub = cell.PowerAvgW is > 0 ? $"FPS · {cell.PowerAvgW:F0}W" : "FPS";
                        g.DrawString(sub, unitFont, supUnitFg,
                            new RectangleF(cx + 1, ry + 24, cellW - 2, 15), centerFmt);
                    }
                    else
                    {
                        g.DrawString("支持", statusFont, supFg, cellRect, centerFmt);
                    }
                }
                else
                {
                    g.FillRectangle(unsupBg, cellRect);
                    g.DrawString("不支持", statusFont, unsupFg, cellRect, centerFmt);
                }
                g.DrawRectangle(gridPen, cx, ry, cellW, rowH);
            }
        }

        // Bold divider between Decode section and Encode section
        if (firstEncodeRow > 0)
        {
            int sepY = ty + groupHdrH + subHdrH + firstEncodeRow * rowH;
            g.DrawLine(sepPen, tx, sepY, tx + tableW, sepY);
        }

        g.DrawRectangle(outerBorderPen, tx, ty, tableW, tableH);

        // Footer legend
        int fy = ty + tableH + 12;
        g.FillRectangle(supBg, tx, fy + 4, 12, 12);
        g.DrawString("支持 (实测 FPS)", footerFont, textSecondary, new RectangleF(tx + 18, fy, 128, 22), leftMidFmt);

        g.FillRectangle(unsupBg, tx + 150, fy + 4, 12, 12);
        g.DrawString("不支持", footerFont, textSecondary, new RectangleF(tx + 168, fy, 60, 22), leftMidFmt);

        g.FillRectangle(errBg, tx + 234, fy + 4, 12, 12);
        g.DrawRectangle(errBorderPen, tx + 234, fy + 4, 12, 12);
        g.DrawString("异常 / 缺素材", footerFont, textSecondary, new RectangleF(tx + 252, fy, 110, 22), leftMidFmt);

        string rightFoot = string.IsNullOrWhiteSpace(report.CpuModel)
            ? "硬件保护协会 GPU 编解码全格式评测工具"
            : $"CPU: {report.CpuModel}  |  硬件保护协会 GPU 编解码全格式评测工具";
        g.DrawString(rightFoot, footerFont, textMuted, new RectangleF(tx + 370, fy, tableW - 370, 22), rightMidFmt);

        return bmp;
    }

    public static List<(string KindLabel, string MetricLabel, string FilePath)> RenderSuiteCharts(
        string outputDir,
        string filePrefix,
        BenchmarkSessionReport report)
    {
        var saved = new List<(string, string, string)>();

        // 0. Full 2D Matrix Summary Image (matches the WPF application's matrix view)
        string matrixFile = Path.Combine(outputDir, $"{filePrefix}-结果矩阵图.png");
        if (SaveMatrixTableImage(matrixFile, report))
        {
            saved.Add(("全格式", "结果矩阵图", matrixFile));
        }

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
