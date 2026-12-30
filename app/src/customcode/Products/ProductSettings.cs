namespace Closeveo;

using System;
using System.Linq;
using Jetveo.Runtime.Api.Documents;

public static class ProductSettings
{
    private static IDocument FirstDocument(Product product, Func<Product, IDocument> field)
    {
        foreach (var p in ProductFamilyUtils.Lineage(product))
        {
            IDocument doc;
            try { doc = field(p); }
            catch (Exception) { doc = null; }
            if (doc != null && doc.HasAnyRevision())
                return doc;
        }
        return null;
    }

    public static IDocument Logo(Product product) => FirstDocument(product, p => p.Logo);
    public static IDocument RefLogo(Product product) => FirstDocument(product, p => p.RefLogo);
    public static IDocument CssFile(Product product) => FirstDocument(product, p => p.ProductCSSFile);

    private static string UrlOf(IDocument doc) => doc == null ? "" : App.Urls.Documents.Generate(doc.GetLatestRevision());

    public static string LogoUrl(Product product) => UrlOf(Logo(product));
    public static string RefLogoUrl(Product product) => UrlOf(RefLogo(product));
    public static string CssUrl(Product product) => UrlOf(CssFile(product));

    public static Currency EffectiveCurrency(Product product)
    {
        foreach (var p in ProductFamilyUtils.Lineage(product))
        {
            var c = p.Currency;
            if (c != null && c != Currency.INHERIT)
                return c;
        }
        return null;
    }

    public static bool RepPicksPriceItems(Product product) =>
        ProductFamilyUtils.Lineage(product).Any(p => p.RepPicksPriceItems);

    public static string CurrencyCode(Product product) => EffectiveCurrency(product)?.Code;

    public static PromptSetting DealSummaryPrompt(Product product)
    {
        foreach (var p in ProductFamilyUtils.Lineage(product))
        {
            var prompt = PromptLookup.Live(p.DealSummaryPrompt);
            if (prompt != null && !string.IsNullOrWhiteSpace(prompt.Prompt))
                return prompt;
        }
        return null;
    }

    public static string DescribeHtml(Product product)
    {
        if (product == null)
            return "";
        string From(Product owner) => owner == null ? "<span style=\"opacity:.65\">" + System.Net.WebUtility.HtmlEncode(App.Translations.Versions.EffNotSet) + "</span>"
            : owner.Id == product.Id ? System.Net.WebUtility.HtmlEncode(App.Translations.Versions.EffOwn) : System.Net.WebUtility.HtmlEncode(Texts.Format(App.Translations.Versions.EffFrom, owner.Name));
        Product OwnerOf(Func<Product, bool> has) => ProductFamilyUtils.Lineage(product).FirstOrDefault(has);
        bool HasDoc(IDocument d) { try { return d != null && d.HasAnyRevision(); } catch (Exception) { return false; } }

        var currency = EffectiveCurrency(product);
        var prompt = DealSummaryPrompt(product);
        var rows = new[]
        {
            (App.Translations.Versions.EffLogo, From(OwnerOf(p => HasDoc(p.Logo)))),
            (App.Translations.Versions.EffRefLogo, From(OwnerOf(p => HasDoc(p.RefLogo)))),
            (App.Translations.Versions.EffStylesheet, From(OwnerOf(p => HasDoc(p.ProductCSSFile)))),
            (App.Translations.Versions.EffCurrency, currency == null ? From(null) : $"{System.Net.WebUtility.HtmlEncode(currency.Code)} ({From(OwnerOf(p => p.Currency != null && p.Currency != Currency.INHERIT))})"),
            (App.Translations.Versions.EffPrompt, prompt == null ? From(null) : $"{System.Net.WebUtility.HtmlEncode(prompt.Name)} ({From(OwnerOf(p => PromptLookup.Live(p.DealSummaryPrompt)?.Id == prompt.Id))})"),
        };
        var path = string.Join(" → ", ProductFamilyUtils.Lineage(product).AsEnumerable().Reverse().Select(p => System.Net.WebUtility.HtmlEncode(p.Name)));
        return "<div style=\"font-size:13px\"><p style=\"margin:0 0 6px\"><b>" + path + "</b></p><table style=\"border-collapse:collapse\">"
            + string.Concat(rows.Select(r => $"<tr><td style=\"padding:2px 12px 2px 0;opacity:.75\">{System.Net.WebUtility.HtmlEncode(r.Item1)}</td><td>{r.Item2}</td></tr>"))
            + "</table><p style=\"margin:6px 0 0;opacity:.65\">" + System.Net.WebUtility.HtmlEncode(App.Translations.Versions.EffHint) + "</p></div>";
    }

    public static IQueryable<Currency> CurrencyOptions(Product parent)
    {
        var hasParent = parent != null;
        return Currency.AllEntries.Where(x => x != Currency.INHERIT || hasParent);
    }
}
