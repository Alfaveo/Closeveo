namespace Closeveo;

 using System.Text;
using System.Text.RegularExpressions;

public class HtmlUtils
{
    public HtmlUtils()
    {
    }

    public static string ProductCss(Product product)
    {
        if (product == null)
            return null;

        try
        {

            var file = ProductSettings.CssFile(product);
            if (file == null)
                return null;

            var css = Encoding.UTF8.GetString(file.GetLatestRevision().Content);

            return css.TrimStart((char)0xFEFF);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string ProductCssForActivity(Activity activity)
    {
        if (activity == null)
            return "";

        var product = activity.DefaultActivity?.Product ?? activity.Deal?.Product;

        return ProductCss(product) ?? "";
    }

    public static string ProductCssForDeal(Deal deal)
    {
        if (deal == null)
            return "";

        return ProductCss(deal.Product) ?? "";
    }

    public static string DocumentRootClass(string css)
    {
        if (string.IsNullOrWhiteSpace(css))
            return "";

        var match = Regex.Match(css, @"\.([a-z0-9]+-document)\b");
        return match.Success ? match.Groups[1].Value : "";
    }

    public static string WrapInDocumentRoot(string css, string bodyHtml)
    {
        if (string.IsNullOrWhiteSpace(bodyHtml))
            return bodyHtml;

        var rootClass = DocumentRootClass(css);

        if (string.IsNullOrEmpty(rootClass) || bodyHtml.Contains(rootClass))
            return bodyHtml;

        return $"<div class=\"{rootClass}\">{bodyHtml}</div>";
    }

    public static string AsActivityDocument(Activity activity, string bodyHtml)
        => WrapInDocumentRoot(ProductCssForActivity(activity), bodyHtml);

    public static bool LooksLikeHtml(string text)
        => !string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith("<", StringComparison.Ordinal);

    private static readonly Regex FencePattern = new Regex(
        @"^\s*```[ \t]*[A-Za-z0-9_+-]*[ \t]*\r?\n(?<body>.*?)\r?\n?\s*```\s*$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex OpeningFenceOnly = new Regex(
        @"^\s*```[ \t]*[A-Za-z0-9_+-]*[ \t]*\r?\n",
        RegexOptions.Compiled);

    public static string StripCodeFences(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;

        text = text.Trim();
        var m = FencePattern.Match(text);
        if (m.Success)
            return m.Groups["body"].Value.Trim();

        if (OpeningFenceOnly.IsMatch(text))
        {
            text = OpeningFenceOnly.Replace(text, string.Empty, 1);
            if (text.TrimEnd().EndsWith("```", StringComparison.Ordinal))
                text = text.TrimEnd().Substring(0, text.TrimEnd().Length - 3);
        }

        return text.Trim();
    }

    private static readonly Regex BodyPattern = new Regex(
        @"<body\b[^>]*>(?<body>.*?)</body\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DocumentNoisePattern = new Regex(
        @"<!DOCTYPE[^>]*>|</?html\b[^>]*>|<head\b[^>]*>.*?</head\s*>|<script\b[^>]*>.*?</script\s*>|<style\b[^>]*>.*?</style\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MailPageNoisePattern = new Regex(
        @"<link\b[^>]*>|<meta\b[^>]*>|<base\b[^>]*>|<title\b[^>]*>.*?</title\s*>|<xml\b[^>]*>.*?</xml\s*>|<!--.*?-->|</?body\b[^>]*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string EmailBodyForDisplay(string html)
        => "<div class=\"appnow-component-htmlrichtextfield\"><label class=\"component-label\">Body</label>"
            + "<div class=\"crm-mail-body\">" + InlineStyles.ToClasses(EmailBody(html), MailClassPrefix) + "</div></div>";

    public static string EmailBodyCss(string html)
        => ".crm-mail-body{overflow-x:auto;max-width:100%;background:#fff;color:#131b1f;padding:12px;border-radius:6px;border:1px solid var(--jv-component-layout-borderColor,#e4e4e0)}.crm-mail-body img{max-width:100%;height:auto}\n"
            + InlineStyles.Rules(EmailBody(html), MailClassPrefix, ".crm-mail-body");

    private const string MailClassPrefix = "ms";

    private static string EmailBody(string html)
        => MailPageNoisePattern.Replace(UnwrapHtmlDocument(html ?? "") ?? "", string.Empty);

    public static string UnwrapHtmlDocument(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        var m = BodyPattern.Match(html);
        if (m.Success)
            html = m.Groups["body"].Value;

        return DocumentNoisePattern.Replace(html, string.Empty).Trim();
    }

    public static string NormalizeAiHtml(string text)
        => UnwrapHtmlDocument(StripCodeFences(text));

    public static string EnsureHtml(string text)
    {
        text = NormalizeAiHtml(text);

        if (string.IsNullOrWhiteSpace(text) || LooksLikeHtml(text))
            return text;

        try
        {
            var html = AppTemplates.MarkdownToHtml.Render(new TemplateObject.MarkdownToHtml { Content = text });
            if (!string.IsNullOrWhiteSpace(html))
                return html;

            App.Log.Warning("EnsureHtml: markdown conversion returned an empty result, keeping the original text.");
        }
        catch (Exception ex)
        {

            App.Log.Error("EnsureHtml: markdown-to-HTML conversion failed, keeping the original text.", ex);
        }

        return text;
    }

    public static string AsDealDocument(Deal deal, string bodyHtml)
        => WrapInDocumentRoot(ProductCssForDeal(deal), bodyHtml);

    public static string PutImage(string body, string token, string url)
    {
        if (string.IsNullOrEmpty(body) || !body.Contains(token))
            return body;

        if (token.EndsWith("_signature_url}}"))
            body = LevelSignatureLines(body);

        if (!string.IsNullOrEmpty(url))
            return body.Replace(token, url);

        var pattern = "<img\\b[^>]*" + Regex.Escape(token) + "[^>]*>";
        body = Regex.Replace(body, pattern, "", RegexOptions.IgnoreCase);

        return body.Replace(token, "");
    }

    private const string SignatureLineStyle = "margin-top:0;height:80px;display:flex;align-items:flex-end;justify-content:center";
    private const string SignatureImageStyle = "max-height:72px;max-width:220px;margin:0 auto 4px";

    private static readonly Regex UnstyledSignatureSlot = new Regex(
        @"<div class=""signature-line""(?![^>]*\bstyle=)([^>]*)>(\s*)<img class=""(customer|provider)-signature""(?![^>]*\bstyle=)([^>]*?)\s*/?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string LevelSignatureLines(string body)
    {
        if (string.IsNullOrEmpty(body) || !body.Contains("signature-line"))
            return body;

        return UnstyledSignatureSlot.Replace(body, m =>
            $"<div class=\"signature-line\" style=\"{SignatureLineStyle}\"{m.Groups[1].Value}>{m.Groups[2].Value}"
            + $"<img class=\"{m.Groups[3].Value}-signature\"{m.Groups[4].Value} style=\"{SignatureImageStyle}\">");
    }
}
