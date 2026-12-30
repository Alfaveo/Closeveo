namespace Closeveo;

using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

public static class ThemeCss
{
    public const string Surface = "--jv-surface-primary-main";
    public const string Surface2 = "--jv-surface-secondary-main";
    public const string Text = "--jv-surface-primary-primaryText";
    public const string Text2 = "--jv-surface-primary-secondaryText";
    public const string Border = "--jv-component-layout-borderColor";
    public const string Primary = "--jv-color-primary-main";

    private static readonly string[] OwnCanvas = { ".deal-chain" };

    private static readonly Regex RuleRx = new Regex(@"(?<sel>[^{}]*)\{(?<body>[^{}]*)\}", RegexOptions.Compiled);
    private static readonly Regex ColorRx = new Regex(@"#(?:[0-9a-fA-F]{6}|[0-9a-fA-F]{3})\b|\bwhite\b|\bblack\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Apply(string css)
    {
        if (string.IsNullOrEmpty(css)) return css ?? "";
        return RuleRx.Replace(css, m =>
        {
            var sel = m.Groups["sel"].Value;
            foreach (var c in OwnCanvas)
                if (sel.Contains(c, StringComparison.Ordinal)) return m.Value;
            return sel + "{" + Body(m.Groups["body"].Value) + "}";
        });
    }

    public static string Body(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Contains("var(--jv-", StringComparison.Ordinal)) return body ?? "";

        if (OwnChip(body)) return body;
        var parts = body.Split(';');
        var hasColor = false;
        string fixedBg = null;
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            var c = p.IndexOf(':');
            if (c <= 0) continue;
            var prop = p.Substring(0, c).Trim().ToLowerInvariant();
            var value = p.Substring(c + 1);
            if (prop == "color") hasColor = true;
            var kind = prop == "color" ? Kind.Text
                : prop == "background" || prop == "background-color" ? Kind.Back
                : prop.StartsWith("border", StringComparison.Ordinal) || prop == "outline" || prop == "box-shadow" ? Kind.Line
                : Kind.None;
            if (kind == Kind.None) continue;
            var themed = ColorRx.Replace(value, cm => Map(cm.Value, kind));
            if (kind == Kind.Back && !themed.Contains("var(", StringComparison.Ordinal) && !themed.Contains("rgba(", StringComparison.Ordinal))
            {
                var bg = ColorRx.Match(value);
                if (bg.Success) fixedBg = bg.Value;
            }
            parts[i] = p.Substring(0, c + 1) + themed;
        }
        var result = string.Join(";", parts);

        if (fixedBg != null && !hasColor && Rgb(fixedBg, out var r, out var g, out var b))
            result = result.TrimEnd().TrimEnd(';') + ";color:" + (Lum(r, g, b) > 0.45 ? "#131b1f" : "#ffffff");
        return result;
    }

    private static bool OwnChip(string body)
    {
        bool paleBack = false, ownText = false;
        foreach (var p in body.Split(';'))
        {
            var c = p.IndexOf(':');
            if (c <= 0) continue;
            var prop = p.Substring(0, c).Trim().ToLowerInvariant();
            var m = ColorRx.Match(p.Substring(c + 1));
            if (!m.Success || !Rgb(m.Value, out var r, out var g, out var b)) continue;
            var neutral = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 12;
            if ((prop == "background" || prop == "background-color") && !neutral && Lum(r, g, b) >= 0.80) paleBack = true;
            if (prop == "color" && !neutral) ownText = true;
        }
        return paleBack && ownText;
    }

    private enum Kind { None, Text, Back, Line }

    private static string Map(string color, Kind kind)
    {
        if (!Rgb(color, out var r, out var g, out var b)) return color;
        var l = Lum(r, g, b);
        var neutral = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 12;
        switch (kind)
        {
            case Kind.Back when neutral && l >= 0.985:
                return Var(Surface, color);
            case Kind.Back when neutral && l >= 0.86:
                return Var(Surface2, color);
            case Kind.Back when !neutral && l >= 0.80:
                return Tint(r, g, b);
            case Kind.Text when neutral && l < 0.30:
                return Var(Text, color);
            case Kind.Text when neutral && l < 0.75:
                return Var(Text2, color);
            case Kind.Line when neutral && l >= 0.72:
                return Var(Border, color);
            case Kind.Line when neutral && l < 0.15:
                return Var(Text, color);
            default:
                return color;
        }
    }

    private static string Var(string name, string fallback) => "var(" + name + "," + fallback + ")";

    private static string Tint(int r, int g, int b)
    {
        var a = Math.Max(0.16, (255 - Math.Min(r, Math.Min(g, b))) / 255.0);
        int Ch(int v) => Math.Clamp((int)Math.Round(255 - (255 - v) / a), 0, 255);
        return "rgba(" + Ch(r) + "," + Ch(g) + "," + Ch(b) + "," + a.ToString("0.###", CultureInfo.InvariantCulture) + ")";
    }

    private static double Lum(int r, int g, int b) => (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;

    private static bool Rgb(string color, out int r, out int g, out int b)
    {
        r = g = b = 0;
        var c = color.Trim().ToLowerInvariant();
        if (c == "white") { r = g = b = 255; return true; }
        if (c == "black") return true;
        if (!c.StartsWith("#", StringComparison.Ordinal)) return false;
        c = c.Substring(1);
        if (c.Length == 3) c = new string(new[] { c[0], c[0], c[1], c[1], c[2], c[2] });
        if (c.Length != 6) return false;
        r = int.Parse(c.Substring(0, 2), NumberStyles.HexNumber);
        g = int.Parse(c.Substring(2, 2), NumberStyles.HexNumber);
        b = int.Parse(c.Substring(4, 2), NumberStyles.HexNumber);
        return true;
    }
}
