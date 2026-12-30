namespace Closeveo;

using System.Text;
using System.Text.RegularExpressions;

public static class DocumentPreview
{
    private const string Prefix = "ds";
    private const string Scope = ".cv-doc";

    private static readonly Regex StyleBlock = new Regex(@"<style\b[^>]*>(?<css>.*?)</style\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex LinkTag = new Regex(@"<link\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Html(GeneratedDocument document)
    {
        if (document == null) return "";
        var html = LinkTag.Replace(StyleBlock.Replace(Render(document), ""), "");
        return "<div class=\"cv-doc\">" + InlineStyles.ToClasses(html, Prefix) + "</div>";
    }

    public static string Css(GeneratedDocument document)
    {
        if (document == null) return "";
        var html = Render(document);
        var sb = new StringBuilder();

        sb.Append(".cv-doc{background:#fff;color:#131b1f;padding:16px;border-radius:6px;border:1px solid var(--jv-component-layout-borderColor,#e4e4e0)}\n");
        sb.Append(HtmlUtils.ProductCss(document.Product) ?? "").Append('\n');

        foreach (Match m in StyleBlock.Matches(html))
            sb.Append(m.Groups["css"].Value).Append('\n');
        sb.Append(InlineStyles.Rules(html, Prefix, Scope));
        return sb.ToString();
    }

    private static string Render(GeneratedDocument document)
        => AppTemplates.Documents.DocumentTemplate.Render(new TemplateObject.DocumentTemplate { Document = document, Body = document.Body }) ?? "";
}
