namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public sealed class OfferSection
{

    public string Body;

    public string Products;

    public string ProductName;
}

public sealed class SectionOfDeal
{
    public DocumentTemplate Template;
    public List<Product> Products = new List<Product>();
}

public static class DocumentPrices
{
    public static List<PriceLine> Lines(AppDatabase db, Deal deal)
        => deal == null || db == null
            ? new List<PriceLine>()
            : From(db.DealItemSet.Where(i => i.Deal == deal).ToList());

    public static List<DealItem> Ordered(IEnumerable<DealItem> items)
        => (items ?? Enumerable.Empty<DealItem>()).Where(i => i != null)
            .OrderBy(i => i.Order)
            .ThenByDescending(i => i.Recurring)
            .ThenByDescending(i => i.Price)
            .ThenBy(i => i.Name)
            .ToList();

    public static List<PriceLine> From(IEnumerable<DealItem> items)
        => Ordered(items).Select(i =>
        {
            var product = SalesOrders.ProductOf(i);
            return new PriceLine
            {
                Name = i.Name,
                Description = i.Description,
                Type = i.PriceItemType?.Code,
                Price = i.Price,
                From = i.From,
                To = i.To,
                Count = i.Count,
                Recurring = i.Recurring,
                ValidFrom = i.ValidFrom,
                NextBilling = i.NextBilling,
                EndOfMonthBilling = i.EndOfMonthBilling,
                Manual = i.PriceItem == null,
                SourceTier = i.PriceItem?.PriceTier?.Name,
                Optional = i.Optional,
                Product = DocumentSections.KeyOf(product),
                ProductName = product?.Name ?? "",
            };
        }).ToList();
}

public static class DocumentSections
{

    public const string SlotAttribute = "data-product-sections";

    public const string SectionAttribute = "data-product-section";

    public const string SectionClass = "product-section";

    public const string ProductToken = "{{section_product}}";

    internal static readonly Regex SlotSentinel = new Regex(@"\bdata-product-sections\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionSentinel = new Regex(@"\bdata-product-section\s*=",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool HasSlot(string body) => !string.IsNullOrEmpty(body) && SlotSentinel.IsMatch(body);

    public static bool HasSections(string body) => !string.IsNullOrEmpty(body) && SectionSentinel.IsMatch(body);

    public static string KeyOf(Product product)
        => product == null || product.Id == Guid.Empty ? "" : product.Id.ToString("N");

    public static string Compose(string body, IReadOnlyList<OfferSection> sections)
    {
        if (!HasSlot(body)) return body;

        var places = WidgetGuard.FindBlocks(body, SlotSentinel, out _);
        if (places.Count == 0) return body;

        var rendered = Render(sections);
        var sb = new StringBuilder(body.Length + rendered.Length);
        int pos = 0;
        bool placed = false;

        foreach (var place in places)
        {
            var element = body.Substring(place.Key, place.Value - place.Key);
            var openEnd = PriceSlots.OpeningTagEnd(element);
            var closeStart = element.LastIndexOf('<');

            if (!placed && rendered.Length > 0 && openEnd > 0 && closeStart >= openEnd)
            {
                sb.Append(body, pos, place.Key - pos)
                  .Append(element, 0, openEnd)
                  .Append(rendered)
                  .Append(element, closeStart, element.Length - closeStart);
                placed = true;
            }
            else
            {
                var from = AloneOnLine(body, place.Key, place.Value) ? LineStart(body, place.Key, pos) : place.Key;
                sb.Append(body, pos, from - pos);
            }
            pos = place.Value;
        }

        sb.Append(body, pos, body.Length - pos);
        return sb.ToString();
    }

    private static string Render(IReadOnlyList<OfferSection> sections)
    {
        var sb = new StringBuilder();
        foreach (var section in sections ?? new List<OfferSection>())
        {
            if (section == null || string.IsNullOrWhiteSpace(section.Body)) continue;

            var keys = string.Join(" ", PriceSlots.SplitKeys(section.Products));
            var inner = PriceSlots.Scope(WithoutSlots(section.Body), keys)
                .Replace(ProductToken, DocumentPriceRenderer.Escape(section.ProductName ?? ""));

            sb.Append("<div class=\"").Append(SectionClass).Append("\" ").Append(SectionAttribute).Append("=\"")
              .Append(keys).Append("\">").Append(inner).Append("</div>");
        }
        return sb.ToString();
    }

    private static string WithoutSlots(string body)
    {
        if (!HasSlot(body)) return body;
        var places = WidgetGuard.FindBlocks(body, SlotSentinel, out _);
        if (places.Count == 0) return body;

        var sb = new StringBuilder(body.Length);
        int pos = 0;
        foreach (var place in places)
        {
            sb.Append(body, pos, place.Key - pos);
            pos = place.Value;
        }
        sb.Append(body, pos, body.Length - pos);
        return sb.ToString();
    }

    private static bool AloneOnLine(string body, int start, int end)
    {
        if (end < body.Length && body[end] != '\n' && body[end] != '\r') return false;
        var i = start;
        while (i > 0 && (body[i - 1] == ' ' || body[i - 1] == '\t')) i--;
        return i > 0 && body[i - 1] == '\n';
    }

    private static int LineStart(string body, int start, int floor)
    {
        var i = start;
        while (i > floor && (body[i - 1] == ' ' || body[i - 1] == '\t')) i--;
        if (i > floor && body[i - 1] == '\n') i--;
        if (i > floor && body[i - 1] == '\r') i--;
        return i;
    }

    public static string Describe(string template)
    {
        if (!HasSections(template)) return "";
        return "PRODUCT SECTIONS: the deal sells more than one product. The template has a section for each further "
             + "product, an element marked " + SectionAttribute + ". Keep every section, its marker attribute and its "
             + "place, write in it only about its own product, and never move text or a price block marker from one "
             + "section to another.\n\n";
    }

    public static List<SectionOfDeal> Pick(DocumentTemplate main, Product mainProduct, IEnumerable<Product> itemProducts,
        IEnumerable<DocumentTemplate> candidates)
    {
        var picked = new List<SectionOfDeal>();
        if (main == null || main.ProductSection) return picked;

        var sections = (candidates ?? Enumerable.Empty<DocumentTemplate>())
            .Where(t => t != null && t.ProductSection && !t.Archived && t.Product != null && !Same(t, main)
                && SameTenant(t.Tenant, main.Tenant)
                && (t.DocumentType == null || Same(t.DocumentType, main.DocumentType)))
            .OrderBy(t => t.DocumentType == null ? 1 : 0).ThenBy(t => t.Order).ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        if (sections.Count == 0) return picked;

        var mainLine = LineOf(mainProduct).Concat(LineOf(main.Product)).ToList();
        var seen = new List<Product>();

        foreach (var product in itemProducts ?? Enumerable.Empty<Product>())
        {
            if (product == null || seen.Any(p => Same(p, product))) continue;
            seen.Add(product);

            DocumentTemplate section = null;
            foreach (var step in LineOf(product))
            {
                if (mainLine.Any(p => Same(p, step))) break;
                section = sections.FirstOrDefault(t => Same(t.Product, step));
                if (section != null) break;
            }
            if (section == null) continue;

            var entry = picked.FirstOrDefault(x => Same(x.Template, section));
            if (entry == null)
                picked.Add(entry = new SectionOfDeal { Template = section });
            entry.Products.Add(product);
        }
        return picked;
    }

    public static OfferSection ToSection(SectionOfDeal section) => new OfferSection
    {
        Body = section?.Template?.Body ?? "",
        Products = string.Join(" ", (section?.Products ?? new List<Product>()).Select(KeyOf).Where(k => k.Length > 0)),
        ProductName = string.Join(", ", (section?.Products ?? new List<Product>())
            .Select(p => (p.Name ?? "").Trim()).Where(n => n.Length > 0)),
    };

    private static List<Product> LineOf(Product product)
    {
        var line = new List<Product>();
        for (var p = product; p != null && line.Count < ProductFamilyUtils.MaxDepth && !line.Any(x => Same(x, p)); p = p.ParentProduct)
            line.Add(p);
        return line;
    }

    private static bool Same(Product a, Product b)
        => ReferenceEquals(a, b) || (a != null && b != null && a.Id != Guid.Empty && a.Id == b.Id);

    private static bool Same(DocumentTemplate a, DocumentTemplate b)
        => ReferenceEquals(a, b) || (a != null && b != null && a.Id != Guid.Empty && a.Id == b.Id);

    private static bool Same(DocumentType a, DocumentType b)
        => ReferenceEquals(a, b) || (a != null && b != null && a.Id != Guid.Empty && a.Id == b.Id);

    private static bool SameTenant(Tenant a, Tenant b)
        => ReferenceEquals(a, b) || (a != null && b != null && a.Id != Guid.Empty && a.Id == b.Id);

    public static List<SectionOfDeal> Of(AppDatabase db, GeneratedDocument document)
    {
        var main = document?.DocumentTemplate;
        var deal = document?.Deal;
        if (db == null || main == null || deal == null || main.ProductSection || !HasSlot(main.Body))
            return new List<SectionOfDeal>();

        var ownerTenant = document.Tenant ?? deal.Tenant;
        if (!SameTenant(main.Tenant, ownerTenant))
            return new List<SectionOfDeal>();

        var candidates = Scope.OfTenant(db, ownerTenant, db.DocumentTemplateSet).Where(t => t.ProductSection && !t.Archived).ToList();
        if (candidates.Count == 0) return new List<SectionOfDeal>();

        var items = DocumentPrices.Ordered(db.DealItemSet.Where(i => i.Deal == deal).ToList());
        return Pick(main, deal.Product, items.Select(SalesOrders.ProductOf), candidates);
    }

    public static string TemplateBody(AppDatabase db, GeneratedDocument document)
    {
        var body = document?.DocumentTemplate?.Body ?? "";
        return HasSlot(body) ? Compose(body, Of(db, document).Select(ToSection).ToList()) : body;
    }
}
