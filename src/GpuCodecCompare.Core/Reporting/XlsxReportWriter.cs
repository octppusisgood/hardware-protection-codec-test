using System.Globalization;
using System.IO.Compression;
using System.Text;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;

namespace GpuCodecCompare.Core.Reporting;

/// <summary>
/// Zero-dependency OpenXML (.xlsx) report generator with embedded native Excel bar charts.
/// </summary>
public static class XlsxReportWriter
{
    private sealed record SheetRow(object?[] Cells, int Style = 0);
    private sealed record SheetDef(string Name, List<SheetRow> Rows, double[] Widths, bool HasDrawing = false);

    public static void Write(string path, BenchmarkSessionReport report)
    {
        var decRows = report.Rows.Where(r => r.Direction == CodecDirection.Decode).ToList();
        var encRows = report.Rows.Where(r => r.Direction == CodecDirection.Encode).ToList();
        var decSum = SummaryCalculator.SummarizeDirection(decRows);
        var encSum = SummaryCalculator.SummarizeDirection(encRows);
        var peaks = SummaryCalculator.ComputePeakRows(report.Rows);

        // Sheet 1: 总览与明细
        var s1 = new List<SheetRow>
        {
            new(["GPU 编解码全格式测试报告"], 2),
            new(["被测显卡", report.Target.FullName, "测试引擎", report.Options.EngineModeLabel]),
            new(["引擎版本", report.EngineVersionInfo, "测试模式", $"{report.Options.PipelineModeLabel} · {report.Options.SpeedTierLabel}"]),
            new(["解码摘要", decSum.CompactText, "编码摘要", encSum.CompactText]),
            new([]),
            new(["方向", "格式", "分辨率", "位深", "色度", "编解码器", "支持", "官方标称", "实测帧数", "窗口(s)", "FPS", "MPix/s", "加权MB/s", "码率(Mbps)", "PSNR(dB)", "均值功耗(W)", "净增功耗(W)", "能效(FPS/W)", "备注"], 1)
        };

        foreach (var r in report.Rows)
        {
            s1.Add(new([
                r.DirectionLabel, r.CodecTitle, r.ResolutionName, r.BitLabel, r.ChromaLabel, r.ToolName,
                r.SupportLabel, string.IsNullOrEmpty(r.OfficialStatus) ? "—" : r.OfficialStatus,
                r.Frames, r.ElapsedSeconds, r.Fps, r.MegapixelsPerSec, r.WeightedBandwidthMBps,
                r.BitrateMbps, r.PsnrDb, r.PowerAvgW, r.PowerNetW, r.EfficiencyFpsPerW, r.Note
            ]));
        }

        s1.Add(new([]));
        s1.Add(new(["各格式最高支持规格", "实测最高档位"], 1));
        foreach (var p in peaks) s1.Add(new([p.Name, p.Value]));

        // Sheet 2: 图表数据 + Embedded Charts (skipping empty charts & exact row reference!)
        var chartRows = new List<SheetRow> { new(["图表汇总数据"], 2) };
        var chartXmls = new List<(string ChartXml, int FromRow, int ToRow)>();

        void AddChartBlock(string title, string unit, List<(string Label, double Value)> items)
        {
            if (items.Count == 0) return;
            int headerRow = chartRows.Count + 2; // 1-based Excel row after blank spacer
            chartRows.Add(new([]));
            chartRows.Add(new([title, unit], 1));
            foreach (var item in items) chartRows.Add(new([item.Label, item.Value]));
            int firstDataRow = headerRow + 1;
            int lastDataRow = headerRow + items.Count;
            int anchorStart = chartXmls.Count * 16;
            chartXmls.Add((BuildBarChartXml(title, "图表数据", firstDataRow, lastDataRow), anchorStart, anchorStart + 15));
        }

        AddChartBlock("解码 FPS", "FPS", decRows.Where(r => r.Supported && r.Fps is > 0).Select(r => ($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", r.Fps!.Value)).ToList());
        AddChartBlock("编码 FPS", "FPS", encRows.Where(r => r.Supported && r.Fps is > 0).Select(r => ($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", r.Fps!.Value)).ToList());
        AddChartBlock("解码功耗", "W", decRows.Where(r => r.Supported && r.PowerAvgW is > 0).Select(r => ($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", r.PowerAvgW!.Value)).ToList());
        AddChartBlock("编码功耗", "W", encRows.Where(r => r.Supported && r.PowerAvgW is > 0).Select(r => ($"{r.CodecTitle} {r.ResolutionName} {r.BitLabel} {r.ChromaLabel}", r.PowerAvgW!.Value)).ToList());

        var sheets = new List<SheetDef>
        {
            new("测试报告", s1, [8, 10, 8, 8, 8, 22, 8, 10, 10, 9, 10, 10, 11, 11, 10, 11, 10, 11, 46]),
            new("图表数据", chartRows, [28, 14], HasDrawing: chartXmls.Count > 0)
        };

        if (report.NativeCapabilities.Count > 0)
        {
            var s3 = new List<SheetRow>
            {
                new(["Windows 原生 D3D11 Video + MF 硬件能力探针"], 2),
                new(["格式", "分辨率", "规格", "D3D11硬解", "D3D11 Profile", "MF硬编", "MF硬件编码器", "详情"], 1)
            };
            foreach (var cap in report.NativeCapabilities)
            {
                s3.Add(new([cap.CodecTitle, cap.ResolutionName, cap.ComboDisplay, cap.D3d11DecodeSupported ? "支持" : "不支持", cap.D3d11ProfileName, cap.MfHwEncodeSupported ? "支持" : "不支持", cap.MfEncoderName, cap.Detail]));
            }
            sheets.Add(new("原生驱动能力", s3, [10, 8, 14, 10, 22, 10, 26, 42]));
        }

        WriteZipWorkbook(path, sheets, chartXmls);
    }

    private static void WriteZipWorkbook(string path, List<SheetDef> sheets, List<(string ChartXml, int FromRow, int ToRow)> charts)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        var ct = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>""");
        for (int i = 0; i < sheets.Count; i++)
            ct.Append($"""<Override PartName="/xl/worksheets/sheet{i + 1}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""");
        if (charts.Count > 0)
        {
            ct.Append("""<Override PartName="/xl/drawings/drawing1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawing+xml"/>""");
            for (int c = 0; c < charts.Count; c++)
                ct.Append($"""<Override PartName="/xl/charts/chart{c + 1}.xml" ContentType="application/vnd.openxmlformats-officedocument.drawingml.chart+xml"/>""");
        }
        ct.Append("</Types>");
        AddEntry(zip, "[Content_Types].xml", ct.ToString());

        AddEntry(zip, "_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");

        var wb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
        var wbRels = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (int i = 0; i < sheets.Count; i++)
        {
            wb.Append($"""<sheet name="{Esc(sheets[i].Name)}" sheetId="{i + 1}" r:id="rId{i + 1}"/>""");
            wbRels.Append($"""<Relationship Id="rId{i + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i + 1}.xml"/>""");
        }
        wb.Append("</sheets></workbook>");
        wbRels.Append($"""<Relationship Id="rId{sheets.Count + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
        AddEntry(zip, "xl/workbook.xml", wb.ToString());
        AddEntry(zip, "xl/_rels/workbook.xml.rels", wbRels.ToString());

        AddEntry(zip, "xl/styles.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="3"><font><sz val="10"/><name val="Microsoft YaHei UI"/></font><font><b/><sz val="10"/><color rgb="FFFFFFFF"/><name val="Microsoft YaHei UI"/></font><font><b/><sz val="14"/><color rgb="FF0F172A"/><name val="Microsoft YaHei UI"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF1E3A5F"/></patternFill></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs></styleSheet>""");

        for (int i = 0; i < sheets.Count; i++)
        {
            AddEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", BuildSheetXml(sheets[i]));
            if (sheets[i].HasDrawing)
            {
                AddEntry(zip, $"xl/worksheets/_rels/sheet{i + 1}.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing" Target="../drawings/drawing1.xml"/></Relationships>""");
            }
        }

        if (charts.Count > 0)
        {
            var drw = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart">""");
            var drwRels = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
            for (int c = 0; c < charts.Count; c++)
            {
                AddEntry(zip, $"xl/charts/chart{c + 1}.xml", charts[c].ChartXml);
                drwRels.Append($"""<Relationship Id="rId{c + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart" Target="../charts/chart{c + 1}.xml"/>""");
                drw.Append($"""<xdr:twoCellAnchor><xdr:from><xdr:col>3</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{charts[c].FromRow}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>14</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{charts[c].ToRow}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to><xdr:graphicFrame macro=""><xdr:nvGraphicFramePr><xdr:cNvPr id="{c + 2}" name="Chart {c + 1}"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr><xdr:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/></xdr:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/chart"><c:chart r:id="rId{c + 1}"/></a:graphicData></a:graphic></xdr:graphicFrame><xdr:clientData/></xdr:twoCellAnchor>""");
            }
            drw.Append("</xdr:wsDr>");
            drwRels.Append("</Relationships>");
            AddEntry(zip, "xl/drawings/drawing1.xml", drw.ToString());
            AddEntry(zip, "xl/drawings/_rels/drawing1.xml.rels", drwRels.ToString());
        }
    }

    private static string BuildSheetXml(SheetDef sheet)
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">""");
        if (sheet.Widths.Length > 0)
        {
            sb.Append("<cols>");
            for (int c = 0; c < sheet.Widths.Length; c++)
                sb.Append($"""<col min="{c + 1}" max="{c + 1}" width="{sheet.Widths[c].ToString(CultureInfo.InvariantCulture)}" customWidth="1"/>""");
            sb.Append("</cols>");
        }
        sb.Append("<sheetData>");
        for (int r = 0; r < sheet.Rows.Count; r++)
        {
            var row = sheet.Rows[r];
            sb.Append($"""<row r="{r + 1}">""");
            for (int c = 0; c < row.Cells.Length; c++)
            {
                object? val = row.Cells[c];
                if (val == null) continue;
                string cellRef = $"{ColName(c + 1)}{r + 1}";
                string styleAttr = row.Style > 0 ? $" s=\"{row.Style}\"" : "";
                if (val is int or long or double or float or decimal)
                {
                    string numStr = Convert.ToDouble(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                    sb.Append($"""<c r="{cellRef}"{styleAttr}><v>{numStr}</v></c>""");
                }
                else
                {
                    sb.Append($"""<c r="{cellRef}" t="inlineStr"{styleAttr}><is><t>{Esc(val.ToString())}</t></is></c>""");
                }
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData>");
        if (sheet.HasDrawing) sb.Append("""<drawing r:id="rId1"/>""");
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static string BuildBarChartXml(string title, string sheetName, int firstRow, int lastRow)
    {
        string catRef = $"'{Esc(sheetName)}'!$A${firstRow}:$A${lastRow}";
        string valRef = $"'{Esc(sheetName)}'!$B${firstRow}:$B${lastRow}";
        return $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><c:chartSpace xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><c:chart><c:title><c:tx><c:rich><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>{Esc(title)}</a:t></a:r></a:p></c:rich></c:tx><c:overlay val="0"/></c:title><c:plotArea><c:layout/><c:barChart><c:barDir val="bar"/><c:grouping val="clustered"/><c:ser><c:idx val="0"/><c:order val="0"/><c:cat><c:strRef><c:f>{catRef}</c:f></c:strRef></c:cat><c:val><c:numRef><c:f>{valRef}</c:f></c:numRef></c:val></c:ser><c:axId val="100"/><c:axId val="200"/></c:barChart><c:catAx><c:axId val="100"/><c:scaling><c:orientation val="maxMin"/></c:scaling><c:delete val="0"/><c:axPos val="l"/><c:crossAx val="200"/></c:catAx><c:valAx><c:axId val="200"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="b"/><c:crossAx val="100"/></c:valAx></c:plotArea><c:legend><c:legendPos val="b"/><c:overlay val="0"/></c:legend></c:chart></c:chartSpace>""";
    }

    private static string ColName(int n)
    {
        var sb = new StringBuilder();
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private static void AddEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }

    private static string Esc(string? s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
