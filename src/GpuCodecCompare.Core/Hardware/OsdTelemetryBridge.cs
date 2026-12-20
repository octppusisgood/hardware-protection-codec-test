using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GpuCodecCompare.Core.Hardware;

public sealed record ParsedCodecSpec(
    string CodecName,
    string BitDepth,
    string Chroma,
    bool IsHdr,
    string RawCodec)
{
    public string DisplayLine
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(CodecName)) parts.Add(CodecName);
            if (!string.IsNullOrEmpty(BitDepth)) parts.Add(BitDepth);
            if (!string.IsNullOrEmpty(Chroma)) parts.Add(Chroma);
            if (IsHdr) parts.Add("HDR");
            return parts.Count > 0 ? string.Join(" · ", parts) : "未知编码";
        }
    }
}

public enum OsdDecodeMode
{
    Idle,
    HardwareDecode,
    HardwareEncode,
    HardwareCodecBoth,
    SoftwareDecode,
    GpuRender3D
}

public sealed record OsdDisplaySnapshot(
    OsdDecodeMode Mode,
    string HardwareName,
    string PowerLabel,
    bool PowerAvailable,
    double PowerWatts,
    string PowerSource,
    double DecodePercent,
    double EncodePercent,
    double Render3DPercent,
    string ActiveProcessText,
    StreamVideoSnapshot? Stream,
    bool BridgeListening,
    string GpuName = "",
    double? GpuPowerWatts = null,
    string CpuName = "",
    double? CpuPowerWatts = null,
    bool IsRecording = false,
    int RecordedSamples = 0,
    double RecordedSeconds = 0,
    string RecordingNote = "");

public sealed record StreamVideoSnapshot(
    DateTime UpdatedUtc,
    string SiteHost,
    string PageTitle,
    string RawMimeType,
    ParsedCodecSpec Codec,
    int Width,
    int Height,
    double Fps,
    bool IsPaused,
    bool IsHdr,
    bool IsLocalFile = false,
    string BitrateText = "")
{
    public bool IsFresh => (DateTime.UtcNow - UpdatedUtc).TotalSeconds <= 6.5;

    public string ResolutionFpsText
    {
        get
        {
            string res = Width > 0 && Height > 0 ? $"{Width}×{Height}" : "--";
            string fps = Fps >= 1.0 ? $" @ {Fps:0.#} fps" : "";
            string bitrate = !string.IsNullOrWhiteSpace(BitrateText) ? $" · {BitrateText}" : "";
            string state = IsPaused ? " (已暂停)" : "";
            return $"{res}{fps}{bitrate}{state}";
        }
    }
}

/// <summary>
/// Localhost-only HTTP bridge (http://127.0.0.1:47621/) receiving real-time MSE/HTML5 video
/// codec/bit-depth/resolution/FPS telemetry from the companion Chrome/Edge extension.
/// </summary>
public sealed class OsdTelemetryBridge : IDisposable
{
    public const int DefaultPort = 47621;
    public const string ListenPrefix = "http://127.0.0.1:47621/";

    private readonly object _gate = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private StreamVideoSnapshot? _latest;
    private bool _disposed;

    public bool IsListening { get; private set; }
    public string StatusMessage { get; private set; } = "未启动";

    public void Start()
    {
        if (IsListening || _disposed) return;
        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add(ListenPrefix);
            _listener.Start();
            _cts = new CancellationTokenSource();
            IsListening = true;
            StatusMessage = $"监听中 ({ListenPrefix})";
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            IsListening = false;
            StatusMessage = $"本地桥接启动失败: {ex.Message}";
            try { _listener?.Close(); } catch { }
            _listener = null;
        }
    }

    public StreamVideoSnapshot? GetLatestSnapshot()
    {
        lock (_gate)
        {
            if (_latest == null || !_latest.IsFresh) return null;
            return _latest;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            ctx.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";

            if (ctx.Request.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 204;
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                byte[] okBytes = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"app\":\"GpuCodecCompare\"}");
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = okBytes.Length;
                await ctx.Response.OutputStream.WriteAsync(okBytes);
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                string body = await sr.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(body) && body.Length <= 16_384)
                {
                    IngestPayload(body);
                }
                ctx.Response.StatusCode = 204;
                ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 405;
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    public void IngestPayload(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string host = root.TryGetProperty("host", out var h) ? (h.GetString() ?? "") : "";
        string title = root.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "";
        string mime = root.TryGetProperty("mime", out var m) ? (m.GetString() ?? "") : "";
        int width = root.TryGetProperty("width", out var w) && w.TryGetInt32(out int wi) ? wi : 0;
        int height = root.TryGetProperty("height", out var he) && he.TryGetInt32(out int hi) ? hi : 0;
        double fps = root.TryGetProperty("fps", out var f) && f.TryGetDouble(out double fd) ? fd : 0;
        bool paused = root.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True;
        bool hdrFlag = root.TryGetProperty("hdr", out var hd) && hd.ValueKind == JsonValueKind.True;

        var parsed = ParseCodecString(mime, hdrFlag);
        var snap = new StreamVideoSnapshot(
            UpdatedUtc: DateTime.UtcNow,
            SiteHost: host,
            PageTitle: title,
            RawMimeType: mime,
            Codec: parsed,
            Width: width,
            Height: height,
            Fps: fps,
            IsPaused: paused,
            IsHdr: parsed.IsHdr || hdrFlag);

        lock (_gate)
        {
            // Keep existing non-paused stream if a background paused tab pings.
            if (paused && _latest != null && _latest.IsFresh && !_latest.IsPaused &&
                !string.Equals(_latest.SiteHost, host, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _latest = snap;
        }
    }

    public static ParsedCodecSpec ParseCodecString(string? rawMimeOrCodec, bool hdrHint = false)
    {
        if (string.IsNullOrWhiteSpace(rawMimeOrCodec))
            return new ParsedCodecSpec("未知编码", "", "", hdrHint, "");

        string raw = rawMimeOrCodec.Trim();
        var codecsMatch = Regex.Match(raw, @"codecs\s*=\s*""?([^"";]+)""?", RegexOptions.IgnoreCase);
        string codecList = codecsMatch.Success ? codecsMatch.Groups[1].Value : raw;

        // Pick the video codec token when multiple codecs are listed (e.g. "av01.0.08M.10, opus").
        string token = codecList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(c => !Regex.IsMatch(c, @"^(mp4a|opus|vorbis|flac|ac-3|ec-3|aac|mp3)", RegexOptions.IgnoreCase))
            ?? codecList.Trim();

        string lower = token.ToLowerInvariant();

        // 1. AV1: av01.P.LLT.DD[.M[.CCC[.CP.TC.MC[.F]]]]
        var av1 = Regex.Match(token, @"^av01\.(\d+)\.\d+[MH]\.(\d{2})(?:\.(\d)(?:\.\d{3})?(?:\.(\d{2})\.(\d{2})\.(\d{2}))?)?", RegexOptions.IgnoreCase);
        if (av1.Success)
        {
            int profile = int.Parse(av1.Groups[1].Value);
            int bits = int.Parse(av1.Groups[2].Value);
            string chroma = profile switch
            {
                0 => "4:2:0",
                1 => "4:4:4",
                2 => bits >= 12 ? "4:2:0/4:2:2" : "4:2:2",
                _ => "4:2:0"
            };
            bool isHdr = hdrHint;
            if (av1.Groups[5].Success && int.TryParse(av1.Groups[5].Value, out int transfer))
                if (transfer == 16 || transfer == 18) isHdr = true; // PQ (16) or HLG (18)
            return new ParsedCodecSpec("AV1", $"{bits}-bit", chroma, isHdr, token);
        }
        if (lower.StartsWith("av01") || lower == "av1")
            return new ParsedCodecSpec("AV1", "8-bit", "4:2:0", hdrHint, token);

        // 2. HEVC / H.265: hev1.P... / hvc1.P... / dvh1 / dvhe
        var hevc = Regex.Match(token, @"^(?:hev1|hvc1|dvh1|dvhe)\.(\d+)", RegexOptions.IgnoreCase);
        if (hevc.Success)
        {
            bool isDolbyVision = lower.StartsWith("dvh");
            int profileIdc = int.Parse(hevc.Groups[1].Value);
            string bits = profileIdc switch
            {
                1 => "8-bit",
                2 => "10-bit",
                4 => "10/12-bit",
                _ => isDolbyVision ? "10-bit" : "8-bit"
            };
            string chroma = profileIdc == 4 ? "4:2:2/4:4:4" : "4:2:0";
            string name = isDolbyVision ? "HEVC (Dolby Vision)" : "HEVC";
            return new ParsedCodecSpec(name, bits, chroma, hdrHint || isDolbyVision, token);
        }
        if (lower.Contains("hevc") || lower.Contains("h265"))
            return new ParsedCodecSpec("HEVC", "8/10-bit", "4:2:0", hdrHint, token);

        // 3. VP9: vp09.PP.LL.DD[.CC[.CP.TC.MC]]
        var vp9 = Regex.Match(token, @"^vp09\.(\d{2})\.\d{2}\.(\d{2})(?:\.\d{2}(?:\.\d{2}\.(\d{2}))?)?", RegexOptions.IgnoreCase);
        if (vp9.Success)
        {
            int profile = int.Parse(vp9.Groups[1].Value);
            int bits = int.Parse(vp9.Groups[2].Value);
            string chroma = (profile == 1 || profile == 3) ? "4:2:2/4:4:4" : "4:2:0";
            bool isHdr = hdrHint;
            if (vp9.Groups[3].Success && int.TryParse(vp9.Groups[3].Value, out int tc))
                if (tc == 16 || tc == 18) isHdr = true;
            return new ParsedCodecSpec("VP9", $"{bits}-bit", chroma, isHdr, token);
        }
        if (lower.StartsWith("vp9") || lower.StartsWith("vp09"))
            return new ParsedCodecSpec("VP9", "8-bit", "4:2:0", hdrHint, token);

        // 4. H.264 / AVC: avc1.PPCCLL / avc3.PPCCLL
        var avc = Regex.Match(token, @"^(?:avc1|avc3)\.([0-9A-F]{2})[0-9A-F]{4}", RegexOptions.IgnoreCase);
        if (avc.Success)
        {
            int profileIdc = Convert.ToInt32(avc.Groups[1].Value, 16);
            string bits = profileIdc == 0x6E ? "10-bit" : "8-bit";
            string chroma = profileIdc switch
            {
                0x7A => "4:2:2",
                0xF4 => "4:4:4",
                _ => "4:2:0"
            };
            return new ParsedCodecSpec("H.264", bits, chroma, hdrHint, token);
        }
        if (lower.StartsWith("avc") || lower.Contains("h264"))
            return new ParsedCodecSpec("H.264", "8-bit", "4:2:0", hdrHint, token);

        // 5. VP8
        if (lower.StartsWith("vp8") || lower.StartsWith("vp08"))
            return new ParsedCodecSpec("VP8", "8-bit", "4:2:0", hdrHint, token);

        return new ParsedCodecSpec(token, "", "", hdrHint, token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsListening = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _cts?.Dispose();
    }
}
