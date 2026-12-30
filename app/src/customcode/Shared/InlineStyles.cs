namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

public static class InlineStyles
{
    private static readonly Regex StartTag = new Regex(@"<([a-zA-Z][\w:-]*)(\s[^<>]*?)?(/?)>", RegexOptions.Compiled);
    private static readonly Regex StyleAttr = new Regex(@"\sstyle\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClassAttr = new Regex(@"\sclass\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PropName = new Regex(@"^-?[a-z][a-z0-9-]*$", RegexOptions.Compiled);

    private static readonly HashSet<string> BannedProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "position", "behavior", "-moz-binding", "content", "z-index", "cursor", "pointer-events",
    };

    private static readonly string[] BannedValues = { "url(", "expression(", "javascript:", "@", "<", ">", "{", "}", "\\", " ", "image-set(", "attr(" };

    public static string ToClasses(string html, string prefix)
    {
        if (string.IsNullOrEmpty(html)) return html ?? "";
        return StartTag.Replace(html, m =>
        {
            var attrs = m.Groups[2].Value;
            var style = StyleAttr.Match(attrs);
            if (!style.Success) return m.Value;

            attrs = StyleAttr.Replace(attrs, "", 1);
            var decls = Clean(Value(style));
            if (decls.Length == 0)
                return "<" + m.Groups[1].Value + attrs + m.Groups[3].Value + ">";

            var cls = ClassName(prefix, decls);
            var existing = ClassAttr.Match(attrs);
            if (existing.Success)
                attrs = ClassAttr.Replace(attrs, " class=\"" + WebUtility.HtmlEncode(WebUtility.HtmlDecode(Value(existing))) + " " + cls + "\"", 1);
            else
                attrs += " class=\"" + cls + "\"";
            return "<" + m.Groups[1].Value + attrs + m.Groups[3].Value + ">";
        });
    }

    public static string Rules(string html, string prefix, string scope)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var seen = new HashSet<string>();
        var sb = new StringBuilder();
        foreach (Match m in StartTag.Matches(html))
        {
            var style = StyleAttr.Match(m.Groups[2].Value);
            if (!style.Success) continue;
            var decls = Clean(Value(style));
            if (decls.Length == 0) continue;
            var cls = ClassName(prefix, decls);
            if (seen.Add(cls))
                sb.Append(scope).Append(" .").Append(cls).Append('{').Append(decls).Append('}').Append('\n');
        }
        return sb.ToString();
    }

    public static string Clean(string style)
    {
        if (string.IsNullOrWhiteSpace(style)) return "";
        var text = WebUtility.HtmlDecode(style).Replace("\r", " ").Replace("\n", " ");
        var kept = new List<string>();
        foreach (var part in text.Split(';'))
        {
            var i = part.IndexOf(':');
            if (i <= 0) continue;
            var prop = part.Substring(0, i).Trim().ToLowerInvariant();
            var value = part.Substring(i + 1).Trim();
            if (value.Length == 0 || !PropName.IsMatch(prop) || BannedProps.Contains(prop)) continue;
            var lower = value.ToLowerInvariant();
            if (BannedValues.Any(b => lower.Contains(b))) continue;
            kept.Add(prop + ":" + value);
        }
        return string.Join(";", kept);
    }

    private static string Value(Match m)
        => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;

    private static string ClassName(string prefix, string decls)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(decls));
        return prefix + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }
}
