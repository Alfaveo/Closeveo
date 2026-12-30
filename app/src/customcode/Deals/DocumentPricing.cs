namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public sealed class PriceLine
{
    public string Name;
    public string Description;
    public string Type;
    public decimal Price;
    public decimal From;
    public decimal To;
    public long Count;
    public bool Recurring;
    public bool Manual;

    public bool Optional;

    public DateTime? ValidFrom;
    public DateTime? NextBilling;
    public bool EndOfMonthBilling;

    public string SourceTier;

    public string Product;
    public string ProductName;
}

public static class PriceItemTypeCodes
{
    public const string Fixed = "FIXED";
    public const string From = "FROM";
    public const string Unit = "UNIT";
    public const string Band = "BAND";
    public const string Custom = "CUSTOM";
}

public sealed class PriceRenderOptions
{
    public string CurrencyCode = "CZK";
    public string VatSuffix = "excl. VAT";
    public string PerPeriod = "/ month";
    public string OneOffNote = "one-off";
    public string UnitPriceNote = "unit price";
    public string FromNote = "Final price depends on the confirmed scope.";
    public string CustomLabel = "Individual quotation";
    public string CustomNote = "Price depends on the confirmed scope.";
    public string EmptyLabel = "Price depends on the confirmed scope";
    public string OptionalNote = "optional";

    public string FromPrefix = "from ";

    public bool EnglishNumberFormat = true;

    public static PriceRenderOptions ForCurrency(string currencyCode)
    {
        var code = string.IsNullOrWhiteSpace(currencyCode) ? "CZK" : currencyCode.Trim().ToUpperInvariant();

        if (code == "GBP" || code == "EUR")
            return English(code);

        return new PriceRenderOptions { CurrencyCode = code };
    }

    private static PriceRenderOptions English(string code) => new PriceRenderOptions
    {
        CurrencyCode = code,
        VatSuffix = "excl. VAT",
        PerPeriod = "/ month",
        OneOffNote = "one-off",
        UnitPriceNote = "unit price",
        FromNote = "Final price depends on the confirmed scope.",
        CustomLabel = "Individual quotation",
        CustomNote = "Price depends on the confirmed scope.",
        EmptyLabel = "Price depends on the confirmed scope",
        OptionalNote = "optional",
        FromPrefix = "from ",
        EnglishNumberFormat = true,
    };
}

public static class DocumentPriceRenderer
{

    private const string NbspChar = "\u00A0";

    private static readonly NumberFormatInfo CzechNumbers = new NumberFormatInfo
    {
        NumberGroupSeparator = NbspChar,
        NumberDecimalSeparator = ",",
        NumberGroupSizes = new[] { 3 },
    };

    private static readonly NumberFormatInfo EnglishNumbers = new NumberFormatInfo
    {
        NumberGroupSeparator = ",",
        NumberDecimalSeparator = ".",
        NumberGroupSizes = new[] { 3 },
    };

    public static string RenderCards(IReadOnlyList<PriceLine> lines, PriceRenderOptions options)
    {
        options = options ?? new PriceRenderOptions();

        if (lines == null || lines.Count == 0)
            return $"<div class=\"price-card\"><strong>{Escape(options.EmptyLabel)}</strong></div>";

        var sb = new StringBuilder();
        foreach (var line in lines)
            sb.Append(RenderCard(line, options));
        return sb.ToString();
    }

    public static string RenderCard(PriceLine line, PriceRenderOptions options)
    {
        if (line == null) return "";
        options = options ?? new PriceRenderOptions();

        var amount = FormatAmount(line, options);
        var note = ComposeNote(line, options);

        var sb = new StringBuilder();

        sb.Append(line.Optional ? "<div class=\"price-card price-card-optional\">" : "<div class=\"price-card\">");
        if (!string.IsNullOrWhiteSpace(line.Name))
            sb.Append("<span>").Append(Escape(line.Name)).Append("</span>");
        sb.Append("<strong>").Append(amount).Append("</strong>");

        if (!string.IsNullOrWhiteSpace(note))
            sb.Append("<small>").Append(note).Append("</small>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string FormatAmount(PriceLine line, PriceRenderOptions o)
    {
        var type = NormalizeType(line.Type);

        switch (type)
        {
            case PriceItemTypeCodes.Custom:
                return Escape(o.CustomLabel);

            case PriceItemTypeCodes.From:
                return WithCadence(Prefix(o, line.Price), line, o);

            case PriceItemTypeCodes.Band:

                if (line.From > 0m || line.To > 0m)
                    return WithCadence(FormatRange(line.From, line.To, o), line, o);
                return WithCadence(FormatMoney(line.Price, o), line, o);

            case PriceItemTypeCodes.Unit:

                if (line.Count > 0)
                    return WithCadence(FormatMoney(line.Price * line.Count, o), line, o);
                return WithCadence(FormatMoney(line.Price, o), line, o);

            default:
                return WithCadence(FormatMoney(line.Price, o), line, o);
        }
    }

    private static string Prefix(PriceRenderOptions o, decimal price)
        => o.FromPrefix + FormatMoney(price, o);

    private static string WithCadence(string amount, PriceLine line, PriceRenderOptions o)
    {
        var sb = new StringBuilder(amount);
        if (line.Recurring && !string.IsNullOrWhiteSpace(o.PerPeriod))
            sb.Append(' ').Append(o.PerPeriod);
        if (!string.IsNullOrWhiteSpace(o.VatSuffix))
            sb.Append(' ').Append(o.VatSuffix);
        return sb.ToString();
    }

    private static string ComposeNote(PriceLine line, PriceRenderOptions o)
    {
        var type = NormalizeType(line.Type);
        var parts = new List<string>();

        if (line.Optional && !string.IsNullOrWhiteSpace(o.OptionalNote))
            parts.Add(Escape(o.OptionalNote));

        switch (type)
        {
            case PriceItemTypeCodes.Unit:

                if (line.Count > 0)
                    parts.Add($"{FormatCount(line.Count, o)} × {FormatMoney(line.Price, o)}");
                else
                    parts.Add(Escape(o.UnitPriceNote));
                break;

            case PriceItemTypeCodes.Band:

                if (string.IsNullOrWhiteSpace(line.Description))
                    parts.Add(Escape(o.FromNote));
                break;

            case PriceItemTypeCodes.From:
                if (string.IsNullOrWhiteSpace(line.Description))
                    parts.Add(Escape(o.FromNote));
                break;

            case PriceItemTypeCodes.Custom:
                if (string.IsNullOrWhiteSpace(line.Description))
                    parts.Add(Escape(o.CustomNote));
                break;

            default:
                if (!line.Recurring && !string.IsNullOrWhiteSpace(o.OneOffNote))
                    parts.Add(Escape(o.OneOffNote));
                break;
        }

        if (!string.IsNullOrWhiteSpace(line.Description))
            parts.Add(EscapeMultiline(line.Description));

        return string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static string NormalizeType(string type)
        => string.IsNullOrWhiteSpace(type) ? PriceItemTypeCodes.Fixed : type.Trim().ToUpperInvariant();

    private static string FormatNumber(decimal amount, NumberFormatInfo nfi)
        => amount.ToString(amount == decimal.Truncate(amount) ? "N0" : "N2", nfi)
            .Replace(NbspChar, "&nbsp;");

    public static string FormatMoney(decimal amount, PriceRenderOptions options)
    {
        options = options ?? new PriceRenderOptions();
        var number = FormatNumber(amount, Numbers(options));

        switch (options.CurrencyCode)
        {
            case "GBP": return "£" + number;
            case "EUR": return number + "&nbsp;€";
            default: return number + "&nbsp;CZK";
        }
    }

    private static NumberFormatInfo Numbers(PriceRenderOptions options) =>
        options != null && options.EnglishNumberFormat ? EnglishNumbers : CzechNumbers;

    public static string FormatRange(decimal from, decimal to, PriceRenderOptions options)
    {
        options = options ?? new PriceRenderOptions();

        if (options.CurrencyCode == "GBP")
            return $"{FormatMoney(from, options)}&nbsp;–&nbsp;{FormatMoney(to, options)}";

        return $"{FormatNumber(from, Numbers(options))}&nbsp;–&nbsp;{FormatMoney(to, options)}";
    }

    private static string FormatCount(long count, PriceRenderOptions options) =>
        FormatNumber(count, Numbers(options));

    public static string Escape(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");
    }

    private static string EscapeMultiline(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).Select(Escape);
        return string.Join(" · ", lines);
    }
}

public sealed class SlotReport
{
    public int SlotsFound, SlotsFilled, LinesRendered, Malformed;
    public List<string> Problems { get; } = new List<string>();
    public bool NoSlot => SlotsFound == 0;

    public override string ToString()
    {
        var s = $"{SlotsFilled}/{SlotsFound} slots filled, {LinesRendered} lines";
        if (Malformed > 0) s += $", {Malformed}x unclosed wrapper";
        if (Problems.Count > 0) s += $", {string.Join("; ", Problems)}";
        return s;
    }
}

public static class PriceSlots
{
    public const string Attribute = "data-price-block";

    public const string SlotAll = "all";
    public const string SlotRecurring = "recurring";
    public const string SlotOneOff = "oneoff";

    internal static readonly Regex Sentinel = new Regex(@"\bdata-price-block\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SlotValueRegex = new Regex(
        @"\bdata-price-block\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public const string ProductAttribute = "data-price-product";

    internal static readonly Regex ProductSentinel = new Regex(@"\bdata-price-product\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed class Block
    {
        public int Start, End;
        public string OpenTag, CloseTag, Slot;
        public HashSet<string> Products;
        public IReadOnlyList<PriceLine> Lines;
    }

    public static string Fill(string html, IReadOnlyList<PriceLine> lines, PriceRenderOptions options,
        out SlotReport report)
    {
        report = new SlotReport();

        if (string.IsNullOrEmpty(html) || !Sentinel.IsMatch(html)) return html;

        var found = WidgetGuard.FindBlocks(html, Sentinel, out var malformed);
        report.Malformed = malformed;
        report.SlotsFound = found.Count;
        if (found.Count == 0) return html;

        var blocks = new List<Block>();
        foreach (var b in found)
        {
            var element = html.Substring(b.Key, b.Value - b.Key);
            var openEnd = OpeningTagEnd(element);
            var closeStart = element.LastIndexOf('<');

            if (openEnd <= 0 || closeStart < openEnd)
            {

                report.Problems.Add("price slot could not be parsed, left unchanged");
                continue;
            }

            var openTag = element.Substring(0, openEnd);
            blocks.Add(new Block
            {
                Start = b.Key,
                End = b.Value,
                OpenTag = openTag,
                CloseTag = element.Substring(closeStart),
                Slot = ReadSlotName(openTag),
                Products = ReadProducts(openTag),
            });
        }

        var shown = ForDocument(lines);
        var inSections = new HashSet<PriceLine>();
        foreach (var block in blocks.Where(x => x.Products != null))
        {
            block.Lines = Select(shown.Where(l => block.Products.Contains(l.Product ?? "")), block.Slot);
            inSections.UnionWith(block.Lines);
        }
        foreach (var block in blocks.Where(x => x.Products == null))
            block.Lines = Select(shown.Where(l => !inSections.Contains(l)), block.Slot);

        var sb = new StringBuilder(html.Length);
        int pos = 0;

        foreach (var block in blocks)
        {
            sb.Append(html, pos, block.Start - pos)
              .Append(block.OpenTag)
              .Append(DocumentPriceRenderer.RenderCards(block.Lines, options))
              .Append(block.CloseTag);
            pos = block.End;

            report.SlotsFilled++;
            report.LinesRendered += block.Lines.Count;
        }

        sb.Append(html, pos, html.Length - pos);
        return sb.ToString();
    }

    public static IReadOnlyList<PriceLine> ForDocument(IReadOnlyList<PriceLine> lines) =>
        lines == null ? new List<PriceLine>() : lines.Where(l => !l.Optional).Concat(lines.Where(l => l.Optional)).ToList();

    private static IReadOnlyList<PriceLine> Select(IEnumerable<PriceLine> shown, string slot)
    {
        switch (slot)
        {
            case SlotRecurring: return shown.Where(l => l.Recurring).ToList();
            case SlotOneOff: return shown.Where(l => !l.Recurring).ToList();
            default: return shown.ToList();
        }
    }

    private static string ReadSlotName(string openTag)
    {
        var m = SlotValueRegex.Match(openTag);
        if (!m.Success) return SlotAll;
        var value = m.Groups["v"].Value.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(value) ? SlotAll : value;
    }

    private static HashSet<string> ReadProducts(string openTag)
    {
        var raw = ReadAttribute(openTag, ProductAttribute);
        if (raw == null) return null;
        var keys = SplitKeys(raw);
        return keys.Count == 0 ? null : new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
    }

    private static List<(int FullStart, int End, string Name, string Value)> ScanAttributes(string openTag)
    {
        var list = new List<(int, int, string, string)>();
        if (string.IsNullOrEmpty(openTag)) return list;
        int len = openTag.Length;
        int i = 0;
        if (openTag[0] == '<') i++;
        while (i < len && !char.IsWhiteSpace(openTag[i]) && openTag[i] != '>' && openTag[i] != '/') i++;

        while (i < len)
        {
            int fullStart = i;
            while (i < len && char.IsWhiteSpace(openTag[i])) i++;
            if (i >= len || openTag[i] == '>' || openTag[i] == '/') break;

            int nameStart = i;
            while (i < len && !char.IsWhiteSpace(openTag[i]) && openTag[i] != '=' && openTag[i] != '>' && openTag[i] != '/') i++;
            var name = openTag.Substring(nameStart, i - nameStart);
            if (name.Length == 0) { i++; continue; }

            int ws = i;
            while (i < len && char.IsWhiteSpace(openTag[i])) i++;
            string value = null;
            if (i < len && openTag[i] == '=')
            {
                i++;
                while (i < len && char.IsWhiteSpace(openTag[i])) i++;
                if (i < len && (openTag[i] == '"' || openTag[i] == '\''))
                {
                    char q = openTag[i++];
                    int valStart = i;
                    while (i < len && openTag[i] != q) i++;
                    value = openTag.Substring(valStart, i - valStart);
                    if (i < len && openTag[i] == q) i++;
                }
                else
                {
                    int valStart = i;
                    while (i < len && !char.IsWhiteSpace(openTag[i]) && openTag[i] != '>') i++;
                    value = openTag.Substring(valStart, i - valStart);
                }
            }
            else
            {
                i = ws;
            }
            list.Add((fullStart, i, name, value));
        }
        return list;
    }

    private static string ReadAttribute(string openTag, string name)
    {
        foreach (var a in ScanAttributes(openTag))
            if (string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
                return a.Value;
        return null;
    }

    private static string RemoveAttribute(string openTag, string name)
    {
        var matches = ScanAttributes(openTag)
            .Where(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return openTag;
        var sb = new StringBuilder(openTag.Length);
        int pos = 0;
        foreach (var a in matches)
        {
            sb.Append(openTag, pos, a.FullStart - pos);
            pos = a.End;
        }
        sb.Append(openTag, pos, openTag.Length - pos);
        return sb.ToString();
    }

    internal static List<string> SplitKeys(string keys) =>
        (keys ?? "").Split(new[] { ' ', '\t', '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(k => new string(k.Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_').ToArray()))
            .Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string Scope(string html, string products)
    {
        var keys = SplitKeys(products);
        if (keys.Count == 0 || string.IsNullOrEmpty(html) || !Sentinel.IsMatch(html)) return html;

        var found = WidgetGuard.FindBlocks(html, Sentinel, out _);
        if (found.Count == 0) return html;

        var sb = new StringBuilder(html.Length + found.Count * 64);
        int pos = 0;
        foreach (var b in found)
        {
            var openEnd = OpeningTagEnd(html.Substring(b.Key, b.Value - b.Key));
            if (openEnd <= 0) continue;

            var openTag = RemoveAttribute(html.Substring(b.Key, openEnd), ProductAttribute);
            sb.Append(html, pos, b.Key - pos)
              .Append(openTag, 0, openTag.Length - 1)
              .Append(' ').Append(ProductAttribute).Append("=\"").Append(string.Join(" ", keys)).Append("\">");
            pos = b.Key + openEnd;
        }

        sb.Append(html, pos, html.Length - pos);
        return sb.ToString();
    }

    internal static int OpeningTagEnd(string element)
    {
        char quote = '\0';
        for (int i = 0; i < element.Length; i++)
        {
            char ch = element[i];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch == '"' || ch == '\'') { quote = ch; continue; }
            if (ch == '>') return i + 1;
        }
        return -1;
    }
}

public sealed class PriceBag
{
    public static readonly PriceBag Empty = new PriceBag(new List<string>(), 0);
    public IReadOnlyList<string> Blocks { get; }
    public int Malformed { get; }
    public int Count => Blocks.Count;
    public bool IsEmpty => Blocks.Count == 0;
    public PriceBag(List<string> blocks, int malformed) { Blocks = blocks; Malformed = malformed; }
}

public static class PriceGuard
{
    public const string MarkerPrefix = "[[JVPRICE_";
    public const string MarkerSuffix = "]]";

    private static readonly Regex MarkerRegex = new Regex(
        @"\[\[JVPRICE_(?<n>\d{1,3})\]\]", RegexOptions.Compiled);

    private static readonly Regex MarkerShellRegex = new Regex(
        @"<(?<t>p|span|strong|em|b|i|li|h[1-6])\b[^>]*>\s*(?<m>\[\[JVPRICE_\d{1,3}\]\])\s*</\k<t>\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Protect(string html, out PriceBag bag)
    {
        var result = WidgetGuard.ProtectWith(html, PriceSlots.Sentinel, MarkerPrefix, MarkerSuffix,
            out var kept, out var malformed);
        bag = new PriceBag(kept, malformed);
        return result;
    }

    public static string Restore(string html, PriceBag bag, out WidgetGuard.RestoreReport report)
    {
        if (bag == null) { report = new WidgetGuard.RestoreReport(); return html; }

        var injected = !string.IsNullOrEmpty(html)
            && (PriceSlots.Sentinel.IsMatch(html) || PriceSlots.ProductSentinel.IsMatch(html));
        var restored = WidgetGuard.RestoreWith(html, bag.Blocks, MarkerRegex, MarkerShellRegex, out report);
        if (injected) report.Unknown++;
        return restored;
    }

    public static string Describe(PriceBag bag)
    {
        if (bag == null || bag.IsEmpty) return "";

        var markers = string.Join(", ", Enumerable.Range(1, bag.Count).Select(n => $"{MarkerPrefix}{n}{MarkerSuffix}"));
        return "PRICE BLOCK, rendered in code from the deal's confirmed commercial items:\n"
             + $"{markers}\n"
             + "Reproduce each marker exactly once, unchanged, in the section where it appears. Never delete "
             + "one, never duplicate it, never wrap it in extra markup and never write a price of your own, "
             + "the marker is not an empty element, it is a whole priced section you cannot see.\n\n";
    }

    public static string SummarizeLines(IReadOnlyList<PriceLine> lines)
    {

        var shown = PriceSlots.ForDocument(lines);
        if (shown.Count == 0) return "";

        var byProduct = shown.Select(l => (l.ProductName ?? "").Trim()).Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;

        var sb = new StringBuilder("Commercial lines on this deal (amounts deliberately withheld, they are "
            + "rendered in code):\n");
        foreach (var line in shown)
            sb.AppendLine($"- \"{line.Name}\" ({(line.Recurring ? "recurring" : "one-off")}{(line.Optional ? ", optional add-on" : "")}"
                + $"{(byProduct && !string.IsNullOrWhiteSpace(line.ProductName) ? $", product \"{line.ProductName.Trim()}\"" : "")})");
        sb.AppendLine("Refer to them by name if the prose needs to; never state a figure.");
        if (shown.Any(l => l.Optional))
            sb.AppendLine("An optional add-on is offered for the customer to choose, it is not part of the agreed scope - "
                + "never present it as included.");
        sb.AppendLine();
        return sb.ToString();
    }

    public static string RetryReminder(PriceBag bag)
    {
        if (bag == null || bag.IsEmpty) return "";
        var markers = string.Join(", ", Enumerable.Range(1, bag.Count).Select(n => $"{MarkerPrefix}{n}{MarkerSuffix}"));
        return "REMINDER, your previous answer dropped or altered the price block marker.\n"
             + $"The output MUST contain each of these markers exactly once, unchanged, in place: {markers}\n"
             + "They stand for the price section, re-attached in code. Never delete one, not even when you "
             + "remove an element that looks empty. An offer without a price is not an offer.";
    }
}
