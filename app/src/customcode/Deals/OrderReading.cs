namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

public static class OrderReadingUtils
{

    internal const string Contract = @"You read a customer's ORDER (its text below, read from a PDF or a photo) and list its ordered lines.
The OFFERED ITEMS of the deal follow the order; for each order line that is the same product as an offered item, write that
item's name exactly as given in ""offered"" (else """").
OUTPUT FORMAT - STRICT: a JSON array only, no code fence, no comment:
[{""name"": ""…"", ""code"": ""…"", ""quantity"": 1, ""unitPrice"": 0, ""currency"": ""EUR"", ""offered"": ""…""}]
quantity is a number (1 when not stated); unitPrice a number or null when not stated; code the article number or """".";

    internal static Func<string, string, string> ExtractOverride = null;

    public sealed class Line
    {
        public string Name = "";
        public string Code = "";
        public decimal Quantity = 1;
        public decimal? UnitPrice;
        public string Currency = "";
        public string Offered = "";
    }

    public sealed class Offered
    {
        public Guid Id;
        public string Name = "";
        public decimal Quantity;
        public decimal Price;
    }

    public enum RowKind { Same, Changed, NotOffered, NotOrdered }

    public sealed class Row
    {
        public RowKind Kind;
        public string Name = "";
        public decimal? Ordered;
        public decimal? OfferedQuantity;
        public decimal? OrderPrice;
        public decimal? OfferPrice;
        public Guid? ItemId;
        public decimal Difference => (Ordered ?? 0) - (OfferedQuantity ?? 0);
    }

    public static List<Line> Parse(string answer)
    {
        var result = new List<Line>();
        if (string.IsNullOrWhiteSpace(answer)) return result;
        var start = answer.IndexOf('[');
        var end = answer.LastIndexOf(']');
        if (start < 0 || end <= start) return result;
        try
        {
            using var doc = JsonDocument.Parse(answer.Substring(start, end - start + 1));
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var line = new Line
                {
                    Name = Str(e, "name"),
                    Code = Str(e, "code"),
                    Quantity = Num(e, "quantity") ?? 1,
                    UnitPrice = Num(e, "unitPrice"),
                    Currency = Str(e, "currency"),
                    Offered = Str(e, "offered"),
                };
                if (line.Name != "" || line.Code != "")
                    result.Add(line);
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    private static decimal? Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse((v.GetString() ?? "").Replace(" ", "").Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    public static string Key(string name) => string.Join(" ", (name ?? "").Trim().ToLowerInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

    public static List<Row> Compare(IEnumerable<Line> ordered, IEnumerable<Offered> offered)
    {
        var free = (offered ?? Enumerable.Empty<Offered>()).ToList();
        var rows = new List<Row>();
        foreach (var line in ordered ?? Enumerable.Empty<Line>())
        {
            var match = free.FirstOrDefault(o => line.Offered != "" && Key(o.Name) == Key(line.Offered))
                        ?? free.FirstOrDefault(o => Key(o.Name) == Key(line.Name));
            if (match == null)
            {
                rows.Add(new Row { Kind = RowKind.NotOffered, Name = line.Name, Ordered = line.Quantity, OrderPrice = line.UnitPrice });
                continue;
            }
            free.Remove(match);
            var same = match.Quantity == line.Quantity && (!line.UnitPrice.HasValue || line.UnitPrice.Value == match.Price);
            rows.Add(new Row
            {
                Kind = same ? RowKind.Same : RowKind.Changed,
                Name = match.Name,
                Ordered = line.Quantity,
                OfferedQuantity = match.Quantity,
                OrderPrice = line.UnitPrice,
                OfferPrice = match.Price,
                ItemId = match.Id,
            });
        }
        foreach (var o in free)
            rows.Add(new Row { Kind = RowKind.NotOrdered, Name = o.Name, OfferedQuantity = o.Quantity, OfferPrice = o.Price, ItemId = o.Id });
        return rows;
    }

    public static bool HasChanges(IEnumerable<Row> rows)
        => (rows ?? Enumerable.Empty<Row>()).Any(r => (r.Kind == RowKind.Changed && r.Difference != 0) || r.Kind == RowKind.NotOffered);

    public static string Markdown(IEnumerable<Row> rows)
    {
        var list = (rows ?? Enumerable.Empty<Row>()).ToList();
        if (list.Count == 0) return App.Translations.OrderRead.NothingRead;
        var t = App.Translations.OrderRead;
        var sb = new StringBuilder();
        sb.Append("| ").Append(t.ColItem).Append(" | ").Append(t.ColOrdered).Append(" | ").Append(t.ColOffered).Append(" | ")
          .Append(t.ColDifference).Append(" | ").Append(t.ColPrice).Append(" | ").Append(t.ColState).Append(" |\n");
        sb.Append("|---|---:|---:|---:|---:|---|\n");
        foreach (var r in list)
        {
            sb.Append("| ").Append(Cell(r.Name)).Append(" | ").Append(Qty(r.Ordered)).Append(" | ").Append(Qty(r.OfferedQuantity)).Append(" | ")
              .Append(r.Kind == RowKind.NotOrdered || r.Kind == RowKind.NotOffered ? "" : Signed(r.Difference)).Append(" | ")
              .Append(Prices(r)).Append(" | ").Append(State(r)).Append(" |\n");
        }
        return sb.ToString();
    }

    public static string Html(IEnumerable<Row> rows)
    {
        var list = (rows ?? Enumerable.Empty<Row>()).ToList();
        var t = App.Translations.OrderRead;
        if (list.Count == 0) return "<p>" + E(t.NothingRead) + "</p>";
        const string th = "padding:6px 8px;border-bottom:2px solid #e2e5ea;font-size:11px;text-transform:uppercase;letter-spacing:.05em;color:#666e7a";
        const string td = "padding:6px 8px;font-size:13px;border-bottom:1px solid #e2e5ea";
        var sb = new StringBuilder();
        sb.Append("<table style=\"width:100%;border-collapse:collapse\"><thead><tr>");
        foreach (var (label, right) in new[] { (t.ColItem, false), (t.ColOrdered, true), (t.ColOffered, true), (t.ColDifference, true), (t.ColPrice, true), (t.ColState, false) })
            sb.Append($"<th style=\"{th};text-align:{(right ? "right" : "left")}\">{E(label)}</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var r in list)
        {
            var colour = r.Kind == RowKind.Same ? "#2e7d32" : r.Kind == RowKind.NotOrdered ? "#666e7a" : "#b26a00";
            sb.Append("<tr>")
              .Append($"<td style=\"{td}\">{E(r.Name)}</td>")
              .Append($"<td style=\"{td};text-align:right\">{E(Qty(r.Ordered))}</td>")
              .Append($"<td style=\"{td};text-align:right\">{E(Qty(r.OfferedQuantity))}</td>")
              .Append($"<td style=\"{td};text-align:right\">{E(r.Kind == RowKind.NotOrdered || r.Kind == RowKind.NotOffered ? "" : Signed(r.Difference))}</td>")
              .Append($"<td style=\"{td};text-align:right\">{E(Prices(r))}</td>")
              .Append($"<td style=\"{td};color:{colour};font-weight:600\">{E(State(r))}</td>")
              .Append("</tr>");
        }
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    private static string E(string s) => System.Net.WebUtility.HtmlEncode(s ?? "");

    public static string HtmlOf(OrderReading reading)
        => reading == null ? "" : Html(Compare(Parse(reading.Lines), OfferOf(reading.Deal)));

    private static string State(Row r)
    {
        var t = App.Translations.OrderRead;
        switch (r.Kind)
        {
            case RowKind.Same: return t.StateSame;
            case RowKind.Changed: return r.Difference != 0 ? t.StateQuantity : t.StatePrice;
            case RowKind.NotOffered: return t.StateNotOffered;
            default: return t.StateNotOrdered;
        }
    }

    private static string Prices(Row r)
    {
        if (r.OrderPrice.HasValue && r.OfferPrice.HasValue && r.OrderPrice.Value != r.OfferPrice.Value)
            return Money(r.OrderPrice) + " / " + Money(r.OfferPrice);
        return Money(r.OrderPrice ?? r.OfferPrice);
    }

    private static string Cell(string s) => (s ?? "").Replace("|", "/").Replace("\n", " ").Trim();
    private static string Qty(decimal? q) => q.HasValue ? q.Value.ToString("0.##", CultureInfo.CurrentCulture) : "";
    private static string Signed(decimal d) => d == 0 ? "0" : (d > 0 ? "+" : "") + d.ToString("0.##", CultureInfo.CurrentCulture);
    private static string Money(decimal? m) => m.HasValue ? m.Value.ToString("N2", CultureInfo.CurrentCulture) : "";

    public static string Serialize(List<Line> lines) => JsonSerializer.Serialize(lines.Select(l => new
    {
        name = l.Name, code = l.Code, quantity = l.Quantity, unitPrice = l.UnitPrice, currency = l.Currency, offered = l.Offered,
    }));

    public static List<Offered> OfferOf(Deal deal)
        => (deal?.DealItems ?? new List<DealItem>()).OrderBy(i => i.Order)
            .Select(i => new Offered { Id = i.Id, Name = i.Name ?? "", Quantity = i.Count, Price = i.Price }).ToList();

    public static IQueryable<Attachment> Candidates(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null) return Scope.VisibleAttachments(db.AttachmentSet, db, ctx).Where(x => false);
        return Scope.VisibleAttachments(db.AttachmentSet, db, ctx)
            .Where(a => a.Deal == deal || (a.Activity != null && a.Activity.Deal == deal))
            .Where(a => a.Name.ToLower().EndsWith(".pdf") || a.Name.ToLower().EndsWith(".png") || a.Name.ToLower().EndsWith(".jpg")
                        || a.Name.ToLower().EndsWith(".jpeg") || a.Name.ToLower().EndsWith(".webp"))
            .OrderByDescending(a => a.DateCreated);
    }

    public static OrderReading Read(AppDatabase db, IBusinessContext ctx, Deal deal, Attachment attachment)
    {
        if (deal == null || attachment == null)
            throw new BusinessException(App.Translations.OrderRead.PickFile);
        if (!DocumentReader.CanRead(attachment.Name))
            throw new BusinessException(DocumentReader.UnreadableReason(attachment.Name) ?? App.Translations.OrderRead.CannotRead);

        var text = DocumentReader.Text(db, attachment, deal.Product);
        if (string.IsNullOrWhiteSpace(text))
            throw new BusinessException(App.Translations.OrderRead.CannotRead);

        var offer = OfferOf(deal);
        var lines = Extract(db, deal, offer, text);

        var rows = Compare(lines, offer);
        var reading = new OrderReading
        {
            Name = Texts.Format(App.Translations.OrderRead.ReadingName, attachment.Name ?? ""),
            Deal = deal,
            Attachment = attachment,
            Lines = Serialize(lines),
            Comparison = Markdown(rows),
            Tenant = deal.Tenant ?? TenantContext.ForNew(db, ctx),
        };
        db.OrderReadingSet.Add(reading);
        db.SaveChanges();
        return reading;
    }

    public static List<Line> Extract(AppDatabase db, Deal deal, List<Offered> offer, string text)
    {
        var input = new StringBuilder();
        input.Append("OFFERED ITEMS:\n");
        foreach (var o in offer)
            input.Append("- ").Append(o.Name).Append(" | quantity ").Append(o.Quantity.ToString(CultureInfo.InvariantCulture))
                 .Append(" | unit price ").Append(o.Price.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (offer.Count == 0) input.Append("(none)\n");
        input.Append("\nORDER:\n").Append(text);

        string answer;
        if (ExtractOverride != null)
            answer = ExtractOverride(Contract, input.ToString());
        else
        {
            var setting = PromptLookup.Require(db, DefaultPromptFor.DOCUMENT_READ, deal.Product, "reading an order");
            using (AiCostLedger.Label("Order reading"))
                answer = AiService.Run(db, AiService.ResolveSpec(setting), Contract, input.ToString());
        }

        var lines = Parse(answer);
        if (lines.Count == 0)
            throw new BusinessException(App.Translations.OrderRead.NoLines);

        return lines;
    }

    public static int Apply(AppDatabase db, OrderReading reading)
    {
        if (reading == null || reading.Deal == null) return 0;
        var deal = reading.Deal;
        var rows = Compare(Parse(reading.Lines), OfferOf(deal));
        var changed = 0;
        var order = (deal.DealItems ?? new List<DealItem>()).Select(i => i.Order).DefaultIfEmpty(0).Max();
        foreach (var r in rows)
        {
            if (r.Kind == RowKind.Changed && r.Difference != 0 && r.ItemId.HasValue)
            {
                var item = deal.DealItems.FirstOrDefault(i => i.Id == r.ItemId.Value);
                if (item == null) continue;
                item.Count = (long)Math.Round(r.Ordered ?? item.Count);
                changed++;
            }
            else if (r.Kind == RowKind.NotOffered)
            {
                db.DealItemSet.Add(new DealItem
                {
                    Deal = deal,
                    Name = r.Name,
                    Count = (long)Math.Round(r.Ordered ?? 1),
                    Price = r.OrderPrice ?? 0m,
                    Description = App.Translations.OrderRead.AddedFromOrder,
                    Order = ++order,
                });
                changed++;
            }
        }
        reading.Applied = true;
        db.SaveChanges();
        return changed;
    }
}
