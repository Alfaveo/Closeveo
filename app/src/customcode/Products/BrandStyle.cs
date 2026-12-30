namespace Closeveo;

using System.Globalization;
using System.Text.RegularExpressions;

public static class BrandStyle
{
    public const string Brand = "--brand";
    public const string BrandDark = "--brand-dark";
    public const string BrandSoft = "--brand-soft";
    public const string Accent = "--accent";

    private static readonly Regex HexColour = new Regex(@"^#([0-9a-f]{3}|[0-9a-f]{6})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<string> ParseColours(string value)
    {
        var list = new List<string>();
        foreach (var part in (value ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var hex = Expand(part.Trim().ToLowerInvariant());
            if (hex == null || list.Contains(hex)) continue;
            var l = Lightness(hex);
            if (l > 0.92 || l < 0.08) continue;
            list.Add(hex);
        }
        return list;
    }

    public static string WithColours(string css, IReadOnlyList<string> colours)
    {
        if (string.IsNullOrEmpty(css) || colours == null || colours.Count == 0)
            return css;
        var brand = colours[0];
        var values = new Dictionary<string, string>
        {
            [Brand] = brand,
            [BrandDark] = Mix(brand, "#000000", 0.35),
            [BrandSoft] = Mix(brand, "#ffffff", 0.9),
        };
        if (colours.Count > 1)
            values[Accent] = colours[1];
        foreach (var (name, colour) in values)
            css = Regex.Replace(css, @"(?<![\w-])" + Regex.Escape(name) + @"\s*:\s*[^;}]+", name + ":" + colour);
        return css;
    }

    public static bool HasBrandColours(string css) =>
        !string.IsNullOrEmpty(css) && Regex.IsMatch(css, @"(?<![\w-])" + Regex.Escape(Brand) + @"\s*:");

    public static string LogoFileName(string contentType) => contentType switch
    {
        "image/png" => "logo.png",
        "image/jpeg" => "logo.jpg",
        "image/gif" => "logo.gif",
        "image/webp" => "logo.webp",
        _ => "logo.img",
    };

    internal static string Expand(string hex)
    {
        if (hex == null || !HexColour.IsMatch(hex)) return null;
        return hex.Length == 4 ? "#" + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3] : hex;
    }

    private static (int R, int G, int B) Rgb(string hex) =>
        (int.Parse(hex.Substring(1, 2), NumberStyles.HexNumber), int.Parse(hex.Substring(3, 2), NumberStyles.HexNumber),
         int.Parse(hex.Substring(5, 2), NumberStyles.HexNumber));

    internal static double Lightness(string hex)
    {
        var (r, g, b) = Rgb(hex);
        var max = Math.Max(r, Math.Max(g, b)) / 255.0;
        var min = Math.Min(r, Math.Min(g, b)) / 255.0;
        return (max + min) / 2;
    }

    internal static string Mix(string hex, string other, double share)
    {
        var (r1, g1, b1) = Rgb(hex);
        var (r2, g2, b2) = Rgb(other);
        int M(int a, int b) => (int)Math.Round(a + (b - a) * share);
        return $"#{M(r1, r2):x2}{M(g1, g2):x2}{M(b1, b2):x2}";
    }
}
