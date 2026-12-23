using System.Text.RegularExpressions;

namespace GpuCodecCompare.Core.Models;

public static class CodecCatalog
{
    public static readonly IReadOnlyDictionary<string, CodecDescriptor> Codecs = new Dictionary<string, CodecDescriptor>(StringComparer.OrdinalIgnoreCase)
    {
        ["h264"]       = new("h264", "H.264", "h264", "h264_cuvid", "h264_qsv", "h264", "h264", "h264_nvenc", "h264_qsv", "h264_amf", "libx264", "crf", "mkv"),
        ["hevc"]       = new("hevc", "HEVC", "hevc", "hevc_cuvid", "hevc_qsv", "hevc", "hevc", "hevc_nvenc", "hevc_qsv", "hevc_amf", "libx265", "crf", "mkv"),
        ["vp9"]        = new("vp9", "VP9", "vp9", "vp9_cuvid", "vp9_qsv", "vp9", "vp9", "", "vp9_qsv", "", "libvpx-vp9", "vp9", "webm"),
        ["av1"]        = new("av1", "AV1", "av1", "av1_cuvid", "av1_qsv", "av1", "libdav1d", "av1_nvenc", "av1_qsv", "av1_amf", "libsvtav1", "crf", "mkv"),
        ["vp8"]        = new("vp8", "VP8", "vp8", "vp8_cuvid", "vp8_qsv", "vp8", "vp8", "", "", "", "libvpx", "vp9", "webm"),
        ["mpeg2video"] = new("mpeg2video", "MPEG-2", "mpeg2video", "mpeg2_cuvid", "mpeg2_qsv", "mpeg2video", "mpeg2video", "", "mpeg2_qsv", "", "mpeg2video", "qv", "mkv"),
        ["mpeg4"]      = new("mpeg4", "MPEG-4", "mpeg4", "mpeg4_cuvid", "", "mpeg4", "mpeg4", "", "", "", "mpeg4", "qv", "mkv"),
        ["mpeg1video"] = new("mpeg1video", "MPEG-1", "mpeg1video", "mpeg1_cuvid", "", "mpeg1video", "mpeg1video", "", "", "", "mpeg1video", "qv", "mkv"),
        ["mjpeg"]      = new("mjpeg", "MJPEG", "mjpeg_cuvid", "mjpeg_cuvid", "mjpeg_qsv", "mjpeg", "mjpeg", "", "mjpeg_qsv", "", "mjpeg", "qv", "mkv"),
        ["vc1"]        = new("vc1", "VC-1", "vc1", "vc1_cuvid", "vc1_qsv", "vc1", "vc1", "", "", "", "", "qv", "wmv"),
        ["vvc"]        = new("vvc", "H.266", "", "", "vvc_qsv", "vvc", "vvc", "", "", "", "libvvenc", "qp", "mkv")
    };

    public static readonly IReadOnlyList<string> DefaultSoloCodecs = ["h264", "hevc", "vp9", "av1", "mjpeg", "vvc", "vp8", "mpeg2video"];

    public static readonly IReadOnlyDictionary<string, PixelCombo> Combos = new Dictionary<string, PixelCombo>(StringComparer.OrdinalIgnoreCase)
    {
        ["420-8"]  = new("420-8", "420", "4:2:0", 8, "yuv420p", ["yuv420p", "nv12", "yuvj420p"]),
        ["420-10"] = new("420-10", "420", "4:2:0", 10, "yuv420p10le", ["yuv420p10le", "p010le"]),
        ["422-8"]  = new("422-8", "422", "4:2:2", 8, "yuv422p", ["yuv422p", "yuvj422p", "nv16", "yuyv422"]),
        ["422-10"] = new("422-10", "422", "4:2:2", 10, "yuv422p10le", ["yuv422p10le", "p210le", "y210le"]),
        ["444-8"]  = new("444-8", "444", "4:4:4", 8, "yuv444p", ["yuv444p", "yuvj444p", "vuyx", "ayuv"]),
        ["444-10"] = new("444-10", "444", "4:4:4", 10, "yuv444p10le", ["yuv444p10le", "xv30le", "y410", "yuv444p10msble"]),
        ["420-12"] = new("420-12", "420", "4:2:0", 12, "yuv420p12le", ["yuv420p12le", "p012le"]),
        ["422-12"] = new("422-12", "422", "4:2:2", 12, "yuv422p12le", ["yuv422p12le", "p212le", "y212le"]),
        ["444-12"] = new("444-12", "444", "4:4:4", 12, "yuv444p12le", ["yuv444p12le", "xv36le", "yuv444p12msble"])
    };

    public static readonly IReadOnlyList<string> DefaultSoloCombos = ["420-8", "420-10", "420-12", "422-8", "422-10", "422-12", "444-8", "444-10", "444-12"];

    public static readonly IReadOnlyDictionary<string, ResolutionSpec> Resolutions = new Dictionary<string, ResolutionSpec>(StringComparer.OrdinalIgnoreCase)
    {
        ["720p"]  = new("720p", 1280, 720, 0),
        ["1080p"] = new("1080p", 1920, 1080, 1),
        ["4K"]    = new("4K", 3840, 2160, 2),
        ["8K"]    = new("8K", 7680, 4320, 3)
    };

    public static readonly IReadOnlyDictionary<string, string> QsvPresets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["p1"] = "veryfast", ["p2"] = "faster", ["p3"] = "fast", ["p4"] = "medium", ["p5"] = "slow", ["p6"] = "slower", ["p7"] = "veryslow"
    };

    public static readonly IReadOnlyDictionary<string, string> AmfQualities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["p1"] = "speed", ["p2"] = "speed", ["p3"] = "balanced", ["p4"] = "balanced", ["p5"] = "quality", ["p6"] = "quality", ["p7"] = "quality"
    };

    public static readonly IReadOnlyDictionary<string, string> SwPresets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["p1"] = "veryfast", ["p2"] = "faster", ["p3"] = "fast", ["p4"] = "medium", ["p5"] = "slow", ["p6"] = "slower", ["p7"] = "veryslow"
    };

    public static readonly IReadOnlyDictionary<string, string> SvtPresets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["p1"] = "12", ["p2"] = "11", ["p3"] = "10", ["p4"] = "8", ["p5"] = "6", ["p6"] = "5", ["p7"] = "4"
    };

    public static readonly IReadOnlyDictionary<string, string> Vp9CpuUsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["p1"] = "8", ["p2"] = "7", ["p3"] = "6", ["p4"] = "5", ["p5"] = "4", ["p6"] = "3", ["p7"] = "2"
    };

    public static string? GetUnavailableTestReason(string codecKey, string comboKey, int width, int height)
    {
        var combo = Combos[comboKey];
        return codecKey switch
        {
            "mjpeg" when combo.BitDepth != 8 => "当前 MJPEG 测试素材及编码路径仅支持 8-bit，未判定硬件能力",
            "vp8" when comboKey != "420-8" => "VP8 格式仅定义 4:2:0 8-bit",
            "mpeg2video" when comboKey is not ("420-8" or "422-8") => "当前 MPEG-2 测试路径仅支持 4:2:0/4:2:2 8-bit",
            "mpeg2video" when width > 1920 || height > 1080 => "超出本工具采用的 MPEG-2 高清标准档次",
            "vvc" when comboKey is not ("420-8" or "420-10") => "当前 VVC 素材编码器支持 4:2:0 8/10-bit，未判定硬件能力",
            _ => null
        };
    }

    public static int GetResolutionRank(string? name) => name switch
    {
        "720p" => 0,
        "1080p" => 1,
        "4K" => 2,
        "8K" => 3,
        _ => 99
    };

    public static double GetTargetBitrateMbps(int w, int h, string comboKey = "420-8")
    {
        if (w <= 640 && h <= 384) return 6.0;
        double baseMbps = (w > 3840 || h > 2160) ? 150.0
                        : (w > 1920 || h > 1080) ? 50.0
                        : (w > 1280 || h > 720)  ? 15.0
                        : 8.0;

        string chromaKey = "420";
        int bitDepth = 8;
        if (!string.IsNullOrWhiteSpace(comboKey) && Combos.TryGetValue(comboKey, out var combo))
        {
            chromaKey = combo.ChromaKey;
            bitDepth = combo.BitDepth;
        }

        double chromaMult = chromaKey switch
        {
            "422" => 1.25,
            "444" => 1.50,
            _ => 1.00
        };
        double bitDepthMult = bitDepth switch
        {
            >= 12 => 1.40,
            >= 10 => 1.20,
            _ => 1.00
        };

        return Math.Round(baseMbps * chromaMult * bitDepthMult, 2);
    }

    public static string FormatBitrateK(double mbps) => $"{Math.Max(500, (int)Math.Round(mbps * 1000.0))}k";

    public static string GetTargetBitrateString(int w, int h, string comboKey = "420-8") =>
        FormatBitrateK(GetTargetBitrateMbps(w, h, comboKey));

    public static int GetTargetBitrateBps(int w, int h, string comboKey = "420-8") =>
        (int)Math.Round(GetTargetBitrateMbps(w, h, comboKey) * 1_000_000.0);

    public static string GetGpuShortName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string clean = Regex.Replace(name, @"\(R\)|\(TM\)|\(C\)", "", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        string stripped = Regex.Replace(clean, @"^(NVIDIA\s+GeForce|NVIDIA\s+RTX|NVIDIA|Intel|AMD|Advanced\s+Micro\s+Devices|Moore\s+Threads)\s+", "", RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(stripped) || Regex.IsMatch(stripped, @"^(Graphics|Arc\s+Graphics|UHD\s+Graphics|Iris\s+Xe\s+Graphics|Radeon\s+Graphics|Display|Video\s+Controller)$", RegexOptions.IgnoreCase))
        {
            return clean;
        }
        return Regex.Replace(clean, @"^(NVIDIA\s+GeForce|NVIDIA|Intel|AMD|Advanced\s+Micro\s+Devices)\s+", "", RegexOptions.IgnoreCase).Trim();
    }

    public static string GetSafeFileLabel(string? name)
    {
        string s = Regex.Replace(name ?? "GPU", @"[\\/:*?""<>|]+", "_");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(s) ? "GPU" : s;
    }
}

public static class OfficialNvidiaMatrix
{
    public const string SourceUrl = "https://developer.nvidia.com/video-encode-and-decode-gpu-support-matrix-new";
    public const string Stamp = "2026-09-16";

    private static readonly string[] EncCols =
    [
        "h264|420-8","h264|422-8","h264|444-8","h264|",
        "hevc|420-8","hevc|422-8","hevc|444-8","hevc|","hevc|","hevc|420-10","hevc|",
        "av1|420-8"
    ];

    private static readonly string[] DecCols =
    [
        "mpeg1video|420-8","mpeg2video|420-8","mpeg4|420-8","vc1|420-8","vp8|420-8",
        "vp9|420-8","vp9|420-10","vp9|420-12",
        "h264|420-8","h264|420-10","h264|422-8","h264|422-10",
        "hevc|420-8","hevc|420-10","hevc|420-12","hevc|422-8","hevc|422-10","hevc|422-12",
        "hevc|444-8","hevc|444-10","hevc|444-12",
        "av1|420-8","av1|420-10"
    ];

    private static readonly HashSet<string> NoEncCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "vp9","vp8","mpeg2video","mpeg4","mpeg1video","mjpeg","vc1","vvc"
    };

    private static readonly Regex NoEncCardRx = new(@"\b(MX450|T500|MX570|MX150|MX250|MX330|MX350|P500|P520|GT\s*1030)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NoDecCardRx = new(@"\b(MX450|T500|MX570|MX150|MX250|MX330|MX350|P500|P520)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, Dictionary<CodecDirection, Dictionary<string, Dictionary<string, string>>>> Maps = BuildMaps();

    private static Dictionary<string, Dictionary<CodecDirection, Dictionary<string, Dictionary<string, string>>>> BuildMaps()
    {
        var vectors = new (string Fam, string E, string D)[]
        {
            ("Blackwell",         "YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES", "YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES"),
            ("Ada Lovelace",      "YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,YES",    "YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,YES,YES,YES,YES,YES"),
            ("Ampere",            "YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,NO",     "YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,YES,YES,YES,YES,YES"),
            ("Turing",            "YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,NO",     "YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO"),
            ("Volta",             "YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,NO,NO",      "YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO"),
            ("Hopper",            "",                                                  "YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO"),
            ("Thor",              "YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,NO",     "YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES"),
            ("Pascal",            "YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,NO,NO",      "YES,YES,YES,YES,NO,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO"),
            ("Maxwell (2nd Gen)", "YES,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO",          "YES,YES,YES,YES,YES,NO,NO,NO,YES,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO"),
            ("Maxwell (GM206)",   "YES,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO",          "YES,YES,YES,YES,YES,YES,NO,NO,YES,NO,NO,NO,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO,NO"),
            ("Maxwell (1st Gen)", "YES,NO,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO",           "YES,YES,YES,YES,NO,NO,NO,NO,YES,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO")
        };

        var maps = new Dictionary<string, Dictionary<CodecDirection, Dictionary<string, Dictionary<string, string>>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in vectors)
        {
            var fam = new Dictionary<CodecDirection, Dictionary<string, Dictionary<string, string>>>
            {
                [CodecDirection.Decode] = new(StringComparer.OrdinalIgnoreCase),
                [CodecDirection.Encode] = new(StringComparer.OrdinalIgnoreCase)
            };

            FillSide(fam[CodecDirection.Encode], EncCols, v.E);
            FillSide(fam[CodecDirection.Decode], DecCols, v.D);

            if (fam[CodecDirection.Encode].TryGetValue("av1", out var av1Map) &&
                av1Map.TryGetValue("420-8", out var av1_8) && av1_8 == "不支持")
            {
                av1Map["420-10"] = "不支持";
            }

            maps[v.Fam] = fam;
        }

        AddExtra(maps, "Blackwell", CodecDirection.Encode, "h264", "420-10", "支持");
        AddExtra(maps, "Blackwell", CodecDirection.Encode, "hevc", "444-10", "支持");
        AddExtra(maps, "Blackwell", CodecDirection.Encode, "av1", "420-10", "支持");
        AddExtra(maps, "Ada Lovelace", CodecDirection.Encode, "hevc", "444-10", "支持");
        AddExtra(maps, "Ada Lovelace", CodecDirection.Encode, "av1", "420-10", "支持");
        AddExtra(maps, "Ampere", CodecDirection.Encode, "hevc", "444-10", "支持");
        AddExtra(maps, "Turing", CodecDirection.Encode, "hevc", "444-10", "支持");

        return maps;
    }

    private static void FillSide(Dictionary<string, Dictionary<string, string>> side, string[] cols, string vector)
    {
        if (string.IsNullOrWhiteSpace(vector)) return;
        string[] vals = vector.Split(',');
        for (int i = 0; i < cols.Length && i < vals.Length; i++)
        {
            string[] parts = cols[i].Split('|');
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[1])) continue;
            if (!side.TryGetValue(parts[0], out var inner))
            {
                inner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                side[parts[0]] = inner;
            }
            inner[parts[1]] = vals[i] == "YES" ? "支持" : "不支持";
        }
    }

    private static void AddExtra(
        Dictionary<string, Dictionary<CodecDirection, Dictionary<string, Dictionary<string, string>>>> maps,
        string fam, CodecDirection dir, string codec, string pixKey, string val)
    {
        if (!maps.TryGetValue(fam, out var f)) return;
        if (!f[dir].TryGetValue(codec, out var inner))
        {
            inner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            f[dir][codec] = inner;
        }
        inner[pixKey] = val;
    }

    public static string GetArchitecture(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return "";
        if (Regex.IsMatch(gpuName, @"RTX\s*2050", RegexOptions.IgnoreCase)) return "Ampere";
        if (Regex.IsMatch(gpuName, @"RTX\s*(PRO\s*)?50\d{2}|GB20\d|GB10\b|B100\b|B200\b", RegexOptions.IgnoreCase)) return "Blackwell";
        if (Regex.IsMatch(gpuName, @"RTX\s*(PRO\s*)?40\d{2}|RTX\s*L40S?\b|RTX\s*L4\b|RTX\s*6000\s*Ada|RTX\s*5000\s*Ada|RTX\s*4000\s*Ada|RTX\s*A\d{3}\b", RegexOptions.IgnoreCase)) return "Ada Lovelace";
        if (Regex.IsMatch(gpuName, @"RTX\s*(PRO\s*)?30\d{2}|RTX\s*A\d{4}|A100\b|A30\b|A40\b|A10\b|A16\b", RegexOptions.IgnoreCase)) return "Ampere";
        if (Regex.IsMatch(gpuName, @"RTX\s*(PRO\s*)?20\d{2}|GTX\s*16\d{2}|MX\s*(4\d{2}|5\d{2})|T4\b|T400|T500|T550|T600|T1000|T1200|T2000", RegexOptions.IgnoreCase)) return "Turing";
        if (Regex.IsMatch(gpuName, @"Titan\s*V\b|V100|GV100", RegexOptions.IgnoreCase)) return "Volta";
        if (Regex.IsMatch(gpuName, @"H100|H200|H800|GH200", RegexOptions.IgnoreCase)) return "Hopper";
        if (Regex.IsMatch(gpuName, @"Jetson\s*T\d|IGX\s*T\d", RegexOptions.IgnoreCase)) return "Thor";
        if (Regex.IsMatch(gpuName, @"GTX\s*10\d{2}|GT\s*10\d{2}|MX\s*(1[5-9]\d|2\d{2}|3\d{2})|Quadro\s*P\d|Tesla\s*P\d|\bP4\b|\bP40\b|\bP100\b|Titan\s*X\s*(p\b|\(Pascal\))", RegexOptions.IgnoreCase)) return "Pascal";
        if (Regex.IsMatch(gpuName, @"GTX\s*9[5-9]\d|Titan\s*X(?!\s*p\b|\s*\(Pascal\))", RegexOptions.IgnoreCase)) return "Maxwell (2nd Gen)";
        if (Regex.IsMatch(gpuName, @"GM206|Quadro\s*M2\d{3}|Tesla\s*M4\b", RegexOptions.IgnoreCase)) return "Maxwell (GM206)";
        if (Regex.IsMatch(gpuName, @"GTX\s*9[0-4]\d|GTX\s*8\d{2}|GTX\s*7[45]\d|GT\s*9\d{2}|MX\s*(1[0-4]\d|M\d{3})", RegexOptions.IgnoreCase)) return "Maxwell (1st Gen)";
        return "";
    }

    public static string Lookup(GpuTargetInfo target, CodecDirection direction, string codecKey, string pixKey, int resW = 0, int resH = 0)
    {
        if (target.Vendor != GpuVendor.Nvidia) return "";
        string arch = !string.IsNullOrEmpty(target.OfficialArch) ? target.OfficialArch : GetArchitecture(target.FullName);
        if (string.IsNullOrEmpty(arch) || !Maps.TryGetValue(arch, out var fam)) return "";

        if (direction == CodecDirection.Encode && NoEncCodecs.Contains(codecKey)) return "不支持";
        if (direction == CodecDirection.Encode && pixKey.EndsWith("-12", StringComparison.OrdinalIgnoreCase)) return "不支持";
        if (direction == CodecDirection.Decode && pixKey.EndsWith("-12", StringComparison.OrdinalIgnoreCase) &&
            (codecKey.Equals("h264", StringComparison.OrdinalIgnoreCase) ||
             codecKey.Equals("av1", StringComparison.OrdinalIgnoreCase) ||
             (codecKey.Equals("vp9", StringComparison.OrdinalIgnoreCase) && !pixKey.Equals("420-12", StringComparison.OrdinalIgnoreCase))))
            return "不支持";
        if (direction == CodecDirection.Encode && NoEncCardRx.IsMatch(target.FullName)) return "不支持";
        if (direction == CodecDirection.Decode && NoDecCardRx.IsMatch(target.FullName)) return "不支持";

        if ((resW > 4096 || resH > 4096) && codecKey is "h264" or "mpeg1video" or "mpeg2video" or "mpeg4" or "vc1" or "vp8")
            return "不支持";
        if ((resW > 4096 || resH > 2304) && arch.StartsWith("Maxwell", StringComparison.OrdinalIgnoreCase))
            return "不支持";

        var side = fam[direction];
        if (side.Count == 0) return "不支持";
        if (!side.TryGetValue(codecKey, out var codecMap)) return "未列出";
        return codecMap.TryGetValue(pixKey, out var val) ? val : "未列出";
    }
}
