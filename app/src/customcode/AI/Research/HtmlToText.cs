namespace Closeveo;

using System.Net;
using System.Text.RegularExpressions;

public sealed class PageContent
{
    public string Url;
    public string Title;
    public string Description;
    public string SiteName;
    public string Language;
    public List<string> Headings = new List<string>();
    public string Text = "";
    public bool TextTruncated;
    public List<(string url, string text)> Links = new List<(string, string)>();
    public List<string> LogoUrls = new List<string>();
    public string ThemeColor;

    public List<string> Colors = new List<string>();
}

public static class HtmlToText
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled;

    private static readonly Regex Dropped = new Regex(@"<(script|style|noscript|svg|template|iframe|object)\b[^>]*>.*?</\1\s*>", Opt);
    private static readonly Regex Comments = new Regex(@"<!--.*?-->", Opt);
    private static readonly Regex Title = new Regex(@"<title\b[^>]*>(.*?)</title\s*>", Opt);
    private static readonly Regex Meta = new Regex(@"<meta\b[^>]*>", Opt);
    private static readonly Regex LinkTag = new Regex(@"<link\b[^>]*>", Opt);
    private static readonly Regex Attr = new Regex(@"([a-zA-Z_:\-]+)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", Opt);
    private static readonly Regex Html = new Regex(@"<html\b[^>]*>", Opt);
    private static readonly Regex Heading = new Regex(@"<h([1-3])\b[^>]*>(.*?)</h\1\s*>", Opt);
    private static readonly Regex Anchor = new Regex(@"<a\b([^>]*)>(.*?)</a\s*>", Opt);
    private static readonly Regex Img = new Regex(@"<img\b[^>]*>", Opt);
    private static readonly Regex Block = new Regex(@"<\s*/?\s*(p|div|br|li|ul|ol|tr|td|th|h[1-6]|section|article|header|footer|nav|table|address|blockquote)\b[^>]*>", Opt);
    private static readonly Regex Tag = new Regex(@"<[^>]+>", Opt);
    private static readonly Regex HexColor = new Regex(@"#([0-9a-fA-F]{6}|[0-9a-fA-F]{3})\b", RegexOptions.Compiled);
    private static readonly Regex Spaces = new Regex(@"[ \t ]+", RegexOptions.Compiled);
    private static readonly Regex BlankLines = new Regex(@"\n\s*\n\s*\n+", RegexOptions.Compiled);

    public static PageContent Parse(string html, string pageUrl, int maxTextChars = 12_000)
    {
        var page = new PageContent { Url = pageUrl };
        html ??= "";
        Uri.TryCreate(pageUrl, UriKind.Absolute, out var baseUri);

        page.Colors = HexColor.Matches(html).Select(m => Normalize(m.Value))
            .Where(c => c != "#ffffff" && c != "#000000")
            .GroupBy(c => c).OrderByDescending(g => g.Count()).Take(6).Select(g => g.Key).ToList();

        var clean = Comments.Replace(Dropped.Replace(html, " "), " ");

        var t = Title.Match(clean);
        if (t.Success) page.Title = Inline(t.Groups[1].Value);

        var htmlTag = Html.Match(clean);
        if (htmlTag.Success) page.Language = AttrOf(htmlTag.Value, "lang");

        foreach (Match m in Meta.Matches(clean))
        {
            var name = (AttrOf(m.Value, "name") ?? AttrOf(m.Value, "property") ?? "").ToLowerInvariant();
            var content = AttrOf(m.Value, "content");
            if (string.IsNullOrWhiteSpace(content)) continue;
            switch (name)
            {
                case "description": page.Description ??= Inline(content); break;
                case "og:description": page.Description ??= Inline(content); break;
                case "og:site_name": page.SiteName = Inline(content); break;
                case "og:image": AddUrl(page.LogoUrls, baseUri, content); break;
                case "theme-color": page.ThemeColor = content.Trim(); break;
            }
        }
        foreach (Match m in LinkTag.Matches(clean))
        {
            var rel = (AttrOf(m.Value, "rel") ?? "").ToLowerInvariant();
            if (rel.Contains("icon"))
                AddUrl(page.LogoUrls, baseUri, AttrOf(m.Value, "href"));
        }
        foreach (Match m in Img.Matches(clean))
        {
            var hint = ((AttrOf(m.Value, "src") ?? "") + " " + (AttrOf(m.Value, "alt") ?? "") + " " + (AttrOf(m.Value, "class") ?? "")).ToLowerInvariant();
            if (hint.Contains("logo"))
                AddUrl(page.LogoUrls, baseUri, AttrOf(m.Value, "src"), first: true);
        }

        foreach (Match m in Heading.Matches(clean))
        {
            var heading = Inline(m.Groups[2].Value);
            if (heading.Length > 0 && page.Headings.Count < 30 && !page.Headings.Contains(heading))
                page.Headings.Add(heading);
        }

        foreach (Match m in Anchor.Matches(clean))
        {
            var href = AttrOf("<a " + m.Groups[1].Value + ">", "href");
            if (string.IsNullOrWhiteSpace(href) || href.StartsWith("#") || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (baseUri == null || !Uri.TryCreate(baseUri, WebUtility.HtmlDecode(href.Trim()), out var abs)) continue;
            if (abs.Scheme != Uri.UriSchemeHttp && abs.Scheme != Uri.UriSchemeHttps) continue;
            var url = abs.GetLeftPart(UriPartial.Query);
            if (page.Links.Any(l => l.url == url)) continue;
            page.Links.Add((url, Inline(m.Groups[2].Value)));
            if (page.Links.Count >= 200) break;
        }

        var text = Block.Replace(clean, "\n");
        text = WebUtility.HtmlDecode(Tag.Replace(text, " "));
        text = Spaces.Replace(text, " ");
        text = string.Join("\n", text.Split('\n').Select(l => l.Trim()));
        text = BlankLines.Replace(text, "\n\n").Trim();
        if (text.Length > maxTextChars)
        {
            text = text.Substring(0, maxTextChars);
            page.TextTruncated = true;
        }
        page.Text = text;
        return page;
    }

    internal static string AttrOf(string tag, string name)
    {
        foreach (Match a in Attr.Matches(tag ?? ""))
            if (a.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
                return WebUtility.HtmlDecode(a.Groups[2].Success && a.Groups[2].Length > 0 ? a.Groups[2].Value
                    : a.Groups[3].Success && a.Groups[3].Length > 0 ? a.Groups[3].Value : a.Groups[4].Value);
        return null;
    }

    private static string Inline(string html) =>
        Spaces.Replace(WebUtility.HtmlDecode(Tag.Replace(html ?? "", " ")).Replace('\n', ' ').Replace('\r', ' '), " ").Trim();

    private static void AddUrl(List<string> list, Uri baseUri, string value, bool first = false)
    {
        if (string.IsNullOrWhiteSpace(value) || baseUri == null || !Uri.TryCreate(baseUri, value.Trim(), out var abs)) return;
        if (abs.Scheme != Uri.UriSchemeHttps && abs.Scheme != Uri.UriSchemeHttp) return;
        var url = abs.ToString();
        if (list.Contains(url)) return;
        if (first) list.Insert(0, url); else list.Add(url);
        if (list.Count > 5) list.RemoveAt(list.Count - 1);
    }

    private static string Normalize(string hex)
    {
        var h = hex.ToLowerInvariant();
        return h.Length == 4 ? $"#{h[1]}{h[1]}{h[2]}{h[2]}{h[3]}{h[3]}" : h;
    }
}
