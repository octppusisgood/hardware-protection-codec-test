using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GpuCodecCompare.Core;

// Keep engine diagnostics and classifications in their original form. Translate
// only when displaying or exporting them, including already recorded results.
public static class LocalText
{
    public static readonly string[] Codes = ["zh-CN", "en-US", "ja-JP", "zh-TW"];
    private static volatile int language;
    public static string Code => Codes[language];
    private static readonly Dictionary<string,string[]> catalog = Load();
    private static readonly Dictionary<char,string[]> phrases = catalog.Keys
        .GroupBy(k => k[0]).ToDictionary(g => g.Key, g => g.OrderByDescending(k => k.Length).ToArray());

    private static Dictionary<string,string[]> Load()
    {
        using var stream = typeof(LocalText).Assembly.GetManifestResourceStream("Languages.json");
        return JsonSerializer.Deserialize<Dictionary<string,string[]>>(stream!)!;
    }

    public static void SetLanguage(string code)
    {
        language = Math.Max(0, Array.IndexOf(Codes, code));
        var culture = CultureInfo.GetCultureInfo(Code);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    public static string T(string? source)
    {
        int column = language - 1;
        if (column < 0 || string.IsNullOrEmpty(source)) return source ?? "";
        if (catalog.TryGetValue(source, out var exact)) return exact[column];
        if (!source.AsSpan().ContainsAnyInRange('\u3000','\uffef')) return source;

        // Composite status lines can contain multiple phrases interleaved with
        // measurements. Match longest first, never reprocess translated output.
        var result = new StringBuilder(source.Length);
        for (int i = 0; i < source.Length;)
        {
            char c = source[i];
            if (i + 2 < source.Length && char.IsAsciiLetter(c) && source[i+1] == ':' && source[i+2] == '\\')
            {
                int end = source.IndexOfAny(['\n','\r'], i);
                if (end < 0) end = source.Length;
                result.Append(source, i, end - i);
                i = end;
                continue;
            }
            int start = i;
            if (phrases.TryGetValue(c, out var options))
            {
                foreach (var key in options)
                {
                    if (!source.AsSpan(i).StartsWith(key, StringComparison.Ordinal)) continue;
                    result.Append(catalog[key][column]);
                    i += key.Length;
                    break;
                }
            }
            if (start == i)
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();
    }
}
