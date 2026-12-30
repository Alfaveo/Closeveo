namespace Closeveo;

using System.Text.RegularExpressions;

public static class TextDiff
{
    public const int MaxLines = 1500;
    public const int Context = 1;

    private static readonly Regex BlockEnd = new Regex(@"<\s*(br\s*/?|/\s*(p|div|li|tr|h[1-6]|section|table|ul|ol|blockquote))\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Tag = new Regex(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex StyleBlock = new Regex(@"<(style|script)[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public static List<string> Lines(string text)
    {
        var s = text ?? "";
        if (s.IndexOf('<') >= 0)
        {
            s = StyleBlock.Replace(s, "\n[style]\n");
            s = BlockEnd.Replace(s, "\n");
            s = Tag.Replace(s, "");
            s = System.Net.WebUtility.HtmlDecode(s);
        }
        return s.ReplaceLineEndings("\n").Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0).Take(MaxLines).ToList();
    }

    public enum Kind { Same, Removed, Added }

    public static List<(Kind Kind, string Line)> Diff(string before, string after)
    {
        var a = Lines(before);
        var b = Lines(after);
        var lcs = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var result = new List<(Kind, string)>();
        int x = 0, y = 0;
        while (x < a.Count && y < b.Count)
        {
            if (a[x] == b[y]) { result.Add((Kind.Same, a[x])); x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) result.Add((Kind.Removed, a[x++]));
            else result.Add((Kind.Added, b[y++]));
        }
        while (x < a.Count) result.Add((Kind.Removed, a[x++]));
        while (y < b.Count) result.Add((Kind.Added, b[y++]));
        return result;
    }

    public static string Html(string before, string after, int maxShown = 80)
    {
        var diff = Diff(before, after);
        var keep = new bool[diff.Count];
        for (var i = 0; i < diff.Count; i++)
            if (diff[i].Kind != Kind.Same)
                for (var k = Math.Max(0, i - Context); k <= Math.Min(diff.Count - 1, i + Context); k++)
                    keep[k] = true;
        if (!keep.Any(k => k)) return "";

        var sb = new StringBuilder("<div class=\"text-diff\" style=\"font-family:monospace;font-size:12px;white-space:pre-wrap\">");
        var shown = 0;
        var gap = false;
        for (var i = 0; i < diff.Count; i++)
        {
            if (!keep[i]) { gap = true; continue; }
            if (gap && shown > 0) sb.Append("<div style=\"color:#888\">…</div>");
            gap = false;
            if (++shown > maxShown) { sb.Append("<div style=\"color:#888\">… more changes</div>"); break; }
            var (kind, line) = diff[i];
            var style = kind switch
            {
                Kind.Removed => "background:#fdecea;color:#b71c1c;text-decoration:line-through",
                Kind.Added => "background:#e8f5e9;color:#1b5e20",
                _ => "color:#555",
            };
            var mark = kind switch { Kind.Removed => "- ", Kind.Added => "+ ", _ => "  " };
            sb.Append("<div style=\"").Append(style).Append("\">").Append(mark).Append(FactSheet.Enc(line)).Append("</div>");
        }
        return sb.Append("</div>").ToString();
    }
}
