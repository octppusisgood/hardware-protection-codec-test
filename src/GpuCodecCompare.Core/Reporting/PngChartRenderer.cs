using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;

namespace GpuCodecCompare.Core.Reporting;

public static class PngChartRenderer
{
    public sealed record BarItem(string Label, double Value);

    private static readonly Typeface YaHeiRegular = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface YaHeiBold = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface ConsolasBold = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    /// <summary>
    /// 将全格式结果矩阵图 + 解码/编码 FPS 柱状图 + 解码/编码功耗柱状图合并为一张统一深色风格总览大图 (PNG 字节流)，不落盘散落 PNG。
    /// 纯 WPF DrawingVisual 渲染（零 WinForms / System.Drawing 依赖）。
    /// </summary>
    public static byte[]? RenderCombinedDashboardPngBytes(BenchmarkSessionReport report)
    {
        if (report.Rows.Count == 0) return null;

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return RenderCombinedDashboardCore(report);

        byte[]? result = null;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = RenderCombinedDashboardCore(report); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (captured != null)
            throw new InvalidOperationException("WPF 图表渲染失败", captured);
        return result;
    }

    private static byte[]? RenderCombinedDashboardCore(BenchmarkSessionReport report)
    {
        // Preserve exact display order of directions, codecs, resolutions, and combos
        var dirs = new List<CodecDirection>();
        if (report.Rows.Any(r => r.Direction == CodecDirection.Decode)) dirs.Add(CodecDirection.Decode);
        if (report.Rows.Any(r => r.Direction == CodecDirection.Encode)) dirs.Add(CodecDirection.Encode);
        if (report.Rows.Any(r => r.Combined)) dirs.Add(CodecDirection.Combined);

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
            string dLabel = d == CodecDirection.Combined ? "编解码同时满载" : (d == CodecDirection.Decode ? "解码" : "编码") + (report.Options.StressTest ? "满载" : "");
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

        // Layout metrics (96 DPI logical pixels)
        const int outerPad = 24;
        const int headerAreaH = 114;
        const int leftColW = 156;
        int cellW = colSpecs.Count <= 12 ? 106 : 92;
        const int groupHdrH = 30;
        const int subHdrH = 28;
        const int rowH = 68;
        const int footerH = 44;

        int tableW = leftColW + colSpecs.Count * cellW;
        int totalWidth = Math.Max(1360, tableW + outerPad * 2);
        if (tableW + outerPad * 2 < totalWidth && colSpecs.Count > 0)
        {
            cellW = (totalWidth - outerPad * 2 - leftColW) / colSpecs.Count;
            tableW = leftColW + colSpecs.Count * cellW;
            totalWidth = tableW + outerPad * 2;
        }
        int tableH = groupHdrH + subHdrH + rowSpecs.Count * rowH;
        int matrixHeight = outerPad + headerAreaH + tableH + footerH + outerPad;

        // Bar chart rows (FPS + optional Power)
        var decFps = BuildBarItems(report, CodecDirection.Decode, r => r.Fps);
        var encFps = BuildBarItems(report, CodecDirection.Encode, r => r.Fps);
        var decPwr = BuildBarItems(report, CodecDirection.Decode, r => report.Options.IsBasic ? null : r.PowerAvgW);
        var encPwr = BuildBarItems(report, CodecDirection.Encode, r => report.Options.IsBasic ? null : r.PowerAvgW);

        var chartRows = new List<List<(string Title, string Unit, Color Color, List<BarItem> Items)>>();
        var fpsRow = new List<(string, string, Color, List<BarItem>)>();
        if (decFps.Count > 0) fpsRow.Add(("解码吞吐帧率 (FPS)", "FPS", Rgb(56, 189, 248), decFps));
        if (encFps.Count > 0) fpsRow.Add(("编码吞吐帧率 (FPS)", "FPS", Rgb(52, 211, 153), encFps));
        if (fpsRow.Count > 0) chartRows.Add(fpsRow);

        var pwrRow = new List<(string, string, Color, List<BarItem>)>();
        if (decPwr.Count > 0) pwrRow.Add(("解码平均功耗 (W)", "W", Rgb(245, 158, 11), decPwr));
        if (encPwr.Count > 0) pwrRow.Add(("编码平均功耗 (W)", "W", Rgb(248, 113, 113), encPwr));
        if (pwrRow.Count > 0) chartRows.Add(pwrRow);

        const int sectionGap = 18;
        const int colGap = 18;
        var rowHeights = new List<int>();
        foreach (var row in chartRows)
        {
            int maxItems = row.Max(p => p.Items.Count);
            rowHeights.Add(Math.Max(180, 56 + maxItems * 26 + 20));
        }

        int extraH = chartRows.Count == 0 ? 0 : rowHeights.Sum() + chartRows.Count * sectionGap + outerPad;
        int totalHeight = matrixHeight + extraH;

        var visual = new DrawingVisual();
        TextOptions.SetTextFormattingMode(visual, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.ClearType);

        using (var dc = visual.RenderOpen())
        {
            // Full canvas dark background #0B1120
            dc.DrawRectangle(BrushOf(11, 17, 32), null, new Rect(0, 0, totalWidth, totalHeight));

            // 1. Top: Full 2D Matrix Table
            DrawMatrixSection(dc, report, resolutions, combos, rowSpecs, colSpecs,
                outerPad, headerAreaH, leftColW, cellW, groupHdrH, subHdrH, rowH, tableW, tableH);

            // 2. Bottom: Unified Bar Chart Rows (FPS row + optional Power row)
            int curY = matrixHeight;
            int innerW = totalWidth - outerPad * 2;
            for (int ri = 0; ri < chartRows.Count; ri++)
            {
                var row = chartRows[ri];
                int panelH = rowHeights[ri];
                int count = row.Count;
                int panelW = count == 1 ? innerW : (innerW - colGap * (count - 1)) / count;

                for (int ci = 0; ci < count; ci++)
                {
                    int px = outerPad + ci * (panelW + colGap);
                    var p = row[ci];
                    DrawDarkBarPanel(dc, new Rect(px, curY, panelW, panelH), p.Title, p.Unit, p.Items, p.Color);
                }
                curY += panelH + sectionGap;
            }
        }

        var rtb = new RenderTargetBitmap(totalWidth, totalHeight, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static List<BarItem> BuildBarItems(
        BenchmarkSessionReport report,
        CodecDirection dir,
        Func<BenchCellResult, double?> selector)
    {
        return report.Rows
            .Where(r => r.Direction == dir && r.Supported && !r.BelowTarget && selector(r) is > 0)
            .Select(r => new BarItem($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", selector(r)!.Value))
            .ToList();
    }

    private static void DrawMatrixSection(
        DrawingContext dc,
        BenchmarkSessionReport report,
        List<string> resolutions,
        List<string> combos,
        List<(CodecDirection Dir, string CodecKey, string RowLabel)> rowSpecs,
        List<(string Res, string Combo)> colSpecs,
        int outerPad, int headerAreaH, int leftColW, int cellW,
        int groupHdrH, int subHdrH, int rowH, int tableW, int tableH)
    {
        var cellLookup = new Dictionary<string, BenchCellResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in report.Rows)
            cellLookup[$"{r.Direction}|{r.CodecKey}|{r.ResolutionName}|{r.ComboKey}"] = r;

        var decSum = SummaryCalculator.SummarizeDirection(report.Rows.Where(r => r.Direction == CodecDirection.Decode));
        var encSum = SummaryCalculator.SummarizeDirection(report.Rows.Where(r => r.Direction == CodecDirection.Encode));

        var textPrimary = BrushOf(248, 250, 252);
        var textSecondary = BrushOf(148, 163, 184);
        var textMuted = BrushOf(100, 116, 139);
        var decAccent = BrushOf(56, 189, 248);
        var encAccent = BrushOf(52, 211, 153);

        var supBg = BrushOf(14, 52, 37);
        var supFg = BrushOf(74, 222, 128);
        var supUnitFg = BrushOf(134, 239, 172);
        var downgradeBg = BrushOf(153, 64, 8);
        var downgradeFg = BrushOf(255, 237, 213);
        var unsupBg = BrushOf(56, 21, 33);
        var unsupFg = BrushOf(248, 113, 113);
        var errBg = BrushOf(46, 34, 16);
        var errFg = BrushOf(251, 191, 36);
        var pendBg = BrushOf(22, 32, 50);

        var cardBg = BrushOf(17, 24, 39);
        var hdrBgA = BrushOf(30, 41, 59);
        var hdrBgB = BrushOf(23, 37, 68);
        var subHdrBg = BrushOf(20, 29, 47);
        var rowHdrBg = BrushOf(24, 34, 52);

        var gridPen = PenOf(38, 51, 74, 1.0);
        var sepPen = PenOf(71, 85, 105, 2.0);
        var errBorderPen = PenOf(217, 119, 6, 1.2);
        var outerBorderPen = PenOf(51, 65, 85, 1.5);

        // Header Block
        int hx = outerPad;
        int hy = outerPad;
        DrawTextInRect(dc, $"{report.Target.FullName} — GPU 编解码全格式评测矩阵", YaHeiBold, 20, textPrimary, new Rect(hx, hy, tableW, 28), TextAlignment.Left);

        string modeShort = report.Options.PipelineMode switch
        {
            BenchPipelineMode.Basic => report.Options.PipelineModeLabel,
            BenchPipelineMode.RealPlayback or BenchPipelineMode.RealtimeCapacity => report.Options.PipelineModeLabel,
            BenchPipelineMode.GpuOnly => "单流硬件性能 (优先使用显存零拷贝)",
            _ => "单流平台性能 (内存回传/喂帧)"
        };
        string metaText = $"引擎: {report.Options.EngineModeLabel}   |   模式: {modeShort}   |   时间: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss}";
        DrawTextInRect(dc, metaText, YaHeiRegular, 12.5, textSecondary, new Rect(hx, hy + 34, tableW, 20), TextAlignment.Left);

        DrawTextInRect(dc, $"解码汇总: {decSum.CompactText}", YaHeiBold, 12.5, decAccent, new Rect(hx, hy + 60, tableW, 20), TextAlignment.Left);
        DrawTextInRect(dc, $"编码汇总: {encSum.CompactText}", YaHeiBold, 12.5, encAccent, new Rect(hx, hy + 82, tableW, 20), TextAlignment.Left);

        // Table origin
        int tx = outerPad;
        int ty = outerPad + headerAreaH;
        dc.DrawRectangle(cardBg, null, new Rect(tx, ty, tableW, tableH));

        // Top-left corner header
        dc.DrawRectangle(hdrBgA, gridPen, new Rect(tx, ty, leftColW, groupHdrH + subHdrH));
        DrawTextInRect(dc, "格式 / 分辨率·规格", YaHeiBold, 13.5, textPrimary, new Rect(tx + 8, ty, leftColW - 12, groupHdrH + subHdrH), TextAlignment.Left);

        // Resolution group headers + Combo sub-headers
        int colIdx = 0;
        for (int ri = 0; ri < resolutions.Count; ri++)
        {
            string res = resolutions[ri];
            int gx = tx + leftColW + colIdx * cellW;
            int gw = combos.Count * cellW;
            dc.DrawRectangle((ri % 2 == 0) ? hdrBgB : hdrBgA, gridPen, new Rect(gx, ty, gw, groupHdrH));
            DrawTextInRect(dc, res, YaHeiBold, 13.5, textPrimary, new Rect(gx, ty, gw, groupHdrH), TextAlignment.Center);

            for (int ci = 0; ci < combos.Count; ci++)
            {
                int cx = tx + leftColW + (colIdx + ci) * cellW;
                int cy = ty + groupHdrH;
                dc.DrawRectangle(subHdrBg, gridPen, new Rect(cx, cy, cellW, subHdrH));
                DrawTextInRect(dc, combos[ci], ConsolasBold, 11.5, textSecondary, new Rect(cx, cy, cellW, subHdrH), TextAlignment.Center);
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

            dc.DrawRectangle(rowHdrBg, gridPen, new Rect(tx, ry, leftColW, rowH));
            DrawTextInRect(dc, rowLabel, YaHeiBold, 13, dir == CodecDirection.Decode ? decAccent : encAccent,
                new Rect(tx + 10, ry, leftColW - 14, rowH), TextAlignment.Left);

            for (int cIdx = 0; cIdx < colSpecs.Count; cIdx++)
            {
                var (res, cb) = colSpecs[cIdx];
                int cx = tx + leftColW + cIdx * cellW;
                var cellRect = new Rect(cx + 1, ry + 1, cellW - 2, rowH - 2);
                cellLookup.TryGetValue($"{dir}|{codecKey}|{res}|{cb}", out var cell);

                if (cell == null || cell.State is CellRunState.Pending or CellRunState.Skipped or CellRunState.Running)
                {
                    dc.DrawRectangle(pendBg, null, cellRect);
                    DrawTextInRect(dc, cell?.SupportLabel ?? "未测试", YaHeiBold, 12, textMuted, cellRect, TextAlignment.Center);
                }
                else if (cell.State == CellRunState.Error)
                {
                    dc.DrawRectangle(errBg, errBorderPen, cellRect);
                    DrawTextInRect(dc, cell.SupportLabel, YaHeiBold, 12, errFg, cellRect, TextAlignment.Center);
                }
                else if (cell.BelowTarget)
                {
                    dc.DrawRectangle(BrushOf(255, 218, 85), null, cellRect);
                    DrawTextInRect(dc, cell.SingleRateLabel, YaHeiBold, 12, BrushOf(51, 38, 0), cellRect, TextAlignment.Center);
                }
                else if (cell.Supported)
                {
                    dc.DrawRectangle(supBg, null, cellRect);
                    if (cell.Combined && cell.FullLoad is { } joint)
                    {
                        DrawTextInRect(dc, $"编 {joint.EncodeFps:F1}{cell.LoadMarker}", YaHeiBold, 12, supFg, new Rect(cx + 1, ry + 3, cellW - 2, 22), TextAlignment.Center);
                        DrawTextInRect(dc, $"解 {joint.DecodeFps:F1}", YaHeiBold, 12, supFg, new Rect(cx + 1, ry + 25, cellW - 2, 19), TextAlignment.Center);
                        DrawTextInRect(dc, cell.PowerLabel, YaHeiRegular, 11, supUnitFg, new Rect(cx + 1, ry + 44, cellW - 2, 18), TextAlignment.Center);
                    }
                    else if (cell.IsBasic && cell.Fps is > 0)
                    {
                        DrawTextInRect(dc, $"{cell.Fps:F1} FPS{cell.LoadMarker}", YaHeiBold, 14, supFg, cellRect, TextAlignment.Center);
                    }
                    else if (cell.Fps is > 0)
                    {
                        DrawTextInRect(dc, cell.StreamLabel, YaHeiBold, 15, supFg,
                            new Rect(cx + 1, ry + 3, cellW - 2, 22), TextAlignment.Center);
                        DrawTextInRect(dc, $"{cell.Fps:F1} FPS{cell.LoadMarker}", ConsolasBold, 12, supFg,
                            new Rect(cx + 1, ry + 25, cellW - 2, 19), TextAlignment.Center);
                        DrawTextInRect(dc, cell.PowerLabel, YaHeiRegular, 11, supUnitFg,
                            new Rect(cx + 1, ry + 44, cellW - 2, 18), TextAlignment.Center);
                    }
                    else
                    {
                        DrawTextInRect(dc, "支持", YaHeiBold, 12, supFg, cellRect, TextAlignment.Center);
                    }
                }
                else
                {
                    bool downgraded = cell.FormatDowngraded;
                    dc.DrawRectangle(downgraded ? downgradeBg : unsupBg, null, cellRect);
                    DrawTextInRect(dc, cell.SupportLabel, YaHeiBold, 12, downgraded ? downgradeFg : unsupFg, cellRect, TextAlignment.Center);
                }

                dc.DrawRectangle(null, gridPen, new Rect(cx, ry, cellW, rowH));
            }
        }

        // Bold divider between Decode section and Encode section
        if (firstEncodeRow > 0)
        {
            int sepY = ty + groupHdrH + subHdrH + firstEncodeRow * rowH;
            dc.DrawLine(sepPen, new Point(tx, sepY), new Point(tx + tableW, sepY));
        }

        dc.DrawRectangle(null, outerBorderPen, new Rect(tx, ty, tableW, tableH));

        // Footer legend
        int fy = ty + tableH + 12;
        dc.DrawRectangle(supBg, null, new Rect(tx, fy + 4, 12, 12));
        DrawTextInRect(dc, "支持 (实测 FPS)", YaHeiRegular, 11.5, textSecondary, new Rect(tx + 18, fy, 128, 22), TextAlignment.Left);

        dc.DrawRectangle(unsupBg, null, new Rect(tx + 150, fy + 4, 12, 12));
        DrawTextInRect(dc, "不支持", YaHeiRegular, 11.5, textSecondary, new Rect(tx + 168, fy, 60, 22), TextAlignment.Left);

        dc.DrawRectangle(errBg, errBorderPen, new Rect(tx + 234, fy + 4, 12, 12));
        DrawTextInRect(dc, "测试失败", YaHeiRegular, 11.5, textSecondary, new Rect(tx + 252, fy, 110, 22), TextAlignment.Left);

        int footerStart = 370;
        if (report.Rows.Any(r => r.FormatDowngraded))
        {
            dc.DrawRectangle(downgradeBg, null, new Rect(tx + 364, fy + 4, 12, 12));
            DrawTextInRect(dc, "格式降级", YaHeiRegular, 11.5, textSecondary, new Rect(tx + 382, fy, 70, 22), TextAlignment.Left);
            footerStart = 460;
        }

        string rightFoot = string.IsNullOrWhiteSpace(report.CpuModel)
            ? "硬件保护协会 GPU 编解码全格式评测工具"
            : $"CPU: {report.CpuModel}  |  硬件保护协会 GPU 编解码全格式评测工具";
        DrawTextInRect(dc, rightFoot, YaHeiRegular, 11.5, textMuted, new Rect(tx + footerStart, fy, Math.Max(100, tableW - footerStart), 22), TextAlignment.Right);
    }

    private static void DrawDarkBarPanel(
        DrawingContext dc,
        Rect bounds,
        string title,
        string unit,
        IReadOnlyList<BarItem> items,
        Color barColor)
    {
        var cardBg = BrushOf(17, 24, 39);
        var borderPen = PenOf(51, 65, 85, 1.2);
        var gridPen = PenOf(30, 41, 59, 1.0);
        var titleBrush = BrushOf(248, 250, 252);
        var labelBrush = BrushOf(203, 213, 225);
        var valBrush = BrushOf(241, 245, 249);
        var barBrush = new SolidColorBrush(barColor);
        barBrush.Freeze();
        var barTrackBrush = BrushOf(26, 36, 56);

        dc.DrawRectangle(cardBg, borderPen, bounds);

        // Panel title with colored left accent pill
        dc.DrawRectangle(barBrush, null, new Rect(bounds.X + 14, bounds.Y + 16, 4, 18));
        DrawTextInRect(dc, title, YaHeiBold, 15, titleBrush, new Rect(bounds.X + 24, bounds.Y + 12, bounds.Width - 36, 26), TextAlignment.Left);

        const int topPad = 48;
        const int rowHeight = 26;
        double leftLabelW = Math.Min(215, Math.Max(165, bounds.Width / 3.0));
        const double rightValW = 92;
        double chartLeft = bounds.X + leftLabelW;
        double chartW = Math.Max(80, bounds.Width - leftLabelW - rightValW - 18);
        double chartBottom = bounds.Y + topPad + items.Count * rowHeight;

        for (int s = 0; s <= 4; s++)
        {
            double gx = Math.Round(chartLeft + chartW * (s / 4.0)) + 0.5;
            dc.DrawLine(gridPen, new Point(gx, bounds.Y + topPad - 4), new Point(gx, chartBottom));
        }

        double maxVal = Math.Max(1.0, items.Max(i => i.Value));
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            double y = bounds.Y + topPad + i * rowHeight;
            double barW = Math.Max(3, Math.Round((item.Value / maxVal) * chartW));

            DrawTextInRect(dc, item.Label, YaHeiRegular, 12, labelBrush,
                new Rect(bounds.X + 8, y, leftLabelW - 18, rowHeight), TextAlignment.Right);

            dc.DrawRectangle(barTrackBrush, null, new Rect(chartLeft, y + 6, chartW, rowHeight - 12));
            dc.DrawRectangle(barBrush, null, new Rect(chartLeft, y + 6, barW, rowHeight - 12));

            string vTxt = unit == "W" ? $"{item.Value:F1} W" : $"{item.Value:F1} {unit}";
            DrawTextInRect(dc, vTxt, ConsolasBold, 12, valBrush,
                new Rect(chartLeft + barW + 8, y, rightValW, rowHeight), TextAlignment.Left);
        }
    }

    private static void DrawTextInRect(
        DrawingContext dc,
        string text,
        Typeface typeface,
        double emSize,
        Brush brush,
        Rect rect,
        TextAlignment alignment)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 1 || rect.Height <= 1) return;

        if (typeface != ConsolasBold && LocalText.Code != "zh-CN")
        {
            var family = new FontFamily(LocalText.Code switch
            {
                "ja-JP" => "Yu Gothic UI, Meiryo",
                "zh-TW" => "Microsoft JhengHei UI, Microsoft JhengHei",
                _ => "Segoe UI"
            });
            typeface = new Typeface(family, typeface.Style, typeface.Weight, typeface.Stretch);
        }
        var ft = new FormattedText(
            LocalText.T(text),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            emSize,
            brush,
            1.0)
        {
            MaxTextWidth = rect.Width,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = alignment
        };

        double y = rect.Y + Math.Max(0, (rect.Height - ft.Height) / 2.0);
        dc.DrawText(ft, new Point(rect.X, y));
    }

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static SolidColorBrush BrushOf(byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
        bsh.Freeze();
        return bsh;
    }

    private static Pen PenOf(byte r, byte g, byte b, double thickness)
    {
        var pen = new Pen(BrushOf(r, g, b), thickness);
        pen.Freeze();
        return pen;
    }
}
