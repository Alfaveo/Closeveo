namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class Md
{
    private static readonly Regex Special = new Regex(@"([\\`*_\[\]<>|#~!])", RegexOptions.Compiled);
    private static readonly Regex LeadingBlock = new Regex(@"^(\s*)([-+=]|\d+[.)])", RegexOptions.Compiled);

    public static string E(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = Regex.Replace(text, @"\s*[\r\n]+\s*", " ");
        var escaped = Special.Replace(flat, @"\$1");
        return LeadingBlock.Replace(escaped, m => m.Groups[1].Value + string.Concat(m.Groups[2].Value.Select(c => char.IsDigit(c) ? c.ToString() : "\\" + c)));
    }

    public static string B(string text) => string.IsNullOrEmpty(text) ? "" : "**" + E(text) + "**";

    public static string Link(string label, string url)
        => string.IsNullOrWhiteSpace(url) ? E(label) : "[" + E(label) + "](<" + url.Replace("<", "%3C").Replace(">", "%3E") + ">)";

    public static string Table(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows, params int[] right)
    {
        var sb = new StringBuilder();
        sb.Append("| ").Append(string.Join(" | ", headers.Select(h => h.Length == 0 ? " " : h))).Append(" |\n|");
        for (var i = 0; i < headers.Count; i++)
            sb.Append(right.Contains(i) ? " ---: |" : " --- |");
        sb.Append('\n');
        foreach (var row in rows)
        {
            var cells = Enumerable.Range(0, headers.Count).Select(i => i < row.Count && !string.IsNullOrEmpty(row[i]) ? row[i] : " ");
            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
        }
        return sb.ToString();
    }

    public static string Numbered(IEnumerable<string> items)
        => string.Concat(items.Select((item, i) => $"{i + 1}. {item}\n"));

    public static string Paragraphs(params string[] parts)
        => string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.TrimEnd()));
}
