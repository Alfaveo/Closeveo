namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

public static class OrderImport
{

    public const int MaxBodyLength = 512 * 1024;
    public const int MaxLines = 500;

    public const int MaxKeyLength = 100;
    public const int MaxNameLength = 300;
    public const decimal MaxCount = 1000000m;
    public const decimal MaxPrice = 1000000000000m;

    public const decimal MaxOrderTotal = 1000000000000m;

    public const int Decimals = 4;
    public const int MaxDaysAhead = 366;
    public static readonly DateTime MinDate = new DateTime(2000, 1, 1);

    public const int MaxCandidates = 20;

    public const string HistorySource = "OrdersApi";
    public const string HistoryEvent = "orders.import";

    public const string Created = "CREATED";
    public const string Updated = "UPDATED";
    public const string Unchanged = "UNCHANGED";

    public const string ErrNoToken = "NO_TOKEN";
    public const string ErrModuleOff = "MODULE_OFF";
    public const string ErrInvalidJson = "INVALID_JSON";
    public const string ErrInvalidRequest = "INVALID_REQUEST";
    public const string ErrPartnerNotFound = "PARTNER_NOT_FOUND";
    public const string ErrDealNotFound = "DEAL_NOT_FOUND";
    public const string ErrDealOtherPartner = "DEAL_OTHER_PARTNER";
    public const string ErrDealNotWon = "DEAL_NOT_WON";
    public const string ErrNoWonDeal = "NO_WON_DEAL";
    public const string ErrSeveralDeals = "SEVERAL_DEALS";
    public const string ErrSeveralOrders = "SEVERAL_ORDERS";
    public const string ErrOrderOtherDeal = "ORDER_ON_OTHER_DEAL";
    public const string ErrFailed = "FAILED";

    public const string ReasonUnknownCode = "UNKNOWN_CODE";
    public const string ReasonNoCode = "NO_CODE";

    public sealed class Request
    {
        public string ExternalId = "";
        public string PartnerIco = "";
        public string PartnerErpId = "";
        public string DealNumber = "";
        public OrderKind Kind = OrderKind.ORDER;
        public DateTime Date;
        public List<RequestLine> Lines = new List<RequestLine>();
    }

    public sealed class RequestLine
    {
        public string Code = "";
        public string Name = "";
        public decimal Count;
        public decimal? Price;
    }

    public enum LineMatch { DealItem, PriceItem, None }

    public sealed class PlannedLine
    {

        public int Index;
        public string Code = "";
        public LineMatch Match;
        public DealItem Item;
        public Product Product;
        public string Name = "";
        public decimal Count;
        public decimal Price;
        public string Unit = "";
    }

    public sealed class Candidate
    {
        public string DealNumber = "";
        public string Name = "";
    }

    public sealed class UnmatchedLine
    {
        public int Index;
        public string Code = "";
        public string Name = "";
        public string Reason = "";
    }

    public sealed class Result
    {
        public bool Success;
        public string Message = "";

        public string Error;

        public string Field;
        public List<Candidate> Candidates = new List<Candidate>();
        public int CandidatesTotal;

        public string Status;
        public string OrderNumber = "";
        public string ExternalId = "";
        public string DealNumber = "";
        public string Kind = "";
        public DateTime Date;
        public decimal Total;
        public int Lines;
        public int OnDeal;
        public int InPriceList;
        public List<UnmatchedLine> Unmatched = new List<UnmatchedLine>();

        public Dictionary<string, object> ToJson()
        {
            var json = new Dictionary<string, object>();
            if (!Success)
            {
                json["error"] = Error ?? ErrFailed;
                if (Field != null)
                    json["field"] = Field;
                if (Candidates.Count > 0)
                {
                    json["candidates"] = Candidates.Select(c => new Dictionary<string, object> { ["dealNumber"] = c.DealNumber, ["name"] = c.Name }).ToList();
                    json["candidatesTotal"] = CandidatesTotal;
                }
                return json;
            }
            json["status"] = Status;
            json["order"] = new Dictionary<string, object>
            {
                ["number"] = OrderNumber,
                ["externalId"] = ExternalId,
                ["dealNumber"] = DealNumber,
                ["kind"] = Kind,
                ["date"] = Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["total"] = Total,
            };
            json["lines"] = new Dictionary<string, object>
            {
                ["total"] = Lines,
                ["onDeal"] = OnDeal,
                ["inPriceList"] = InPriceList,
                ["unmatched"] = Unmatched.Count,
            };
            json["unmatchedLines"] = Unmatched.Select(u => new Dictionary<string, object>
            {
                ["index"] = u.Index,
                ["code"] = u.Code,
                ["name"] = u.Name,
                ["reason"] = u.Reason,
            }).ToList();
            return json;
        }
    }

    public sealed class Refused : Exception
    {
        public Refused(string code, string message, string field = null) : base(message)
        {
            Code = code;
            Field = field;
        }

        public string Code { get; }
        public string Field { get; }
        public List<Candidate> Candidates { get; } = new List<Candidate>();
        public int CandidatesTotal { get; set; }

        public Result ToResult()
        {
            var result = new Result { Success = false, Message = Message, Error = Code, Field = Field, CandidatesTotal = CandidatesTotal };
            result.Candidates.AddRange(Candidates);
            return result;
        }
    }

    internal interface IStore
    {
        List<Company> CompaniesByErpId(string erpId);
        List<Company> CompaniesByIco(string ico);
        List<Deal> DealsByNumber(string number);
        List<Deal> WonDealsOf(IReadOnlyList<Company> partners);
        List<SalesOrder> OrdersByExternalId(string externalId);
        List<DealItem> ItemsOf(Deal deal);

        List<PriceItem> PriceItemsByErpId(IReadOnlyList<string> codes);
        List<SalesOrderLine> LinesOf(SalesOrder order);

        SalesOrder Create(Deal deal, OrderKind kind, DateTime day, string externalId);
        SalesOrderLine AddLine(SalesOrder order, PlannedLine line);
        void Remove(SalesOrderLine line);
        void Save(SalesOrder order);
    }

    public static Result Handle(AppDatabase db, string body, IBusinessContext ctx)
    {
        var payload = ctx?.User?.Payload as TenantPayload;

        var viaToken = TenantContext.IsTechnical(ctx) && payload?.TokenId != null;
        var tenant = viaToken ? TenantContext.Current(db, ctx) : null;
        using var language = Texts.For(tenant);
        Result result;
        try
        {
            result = Run(new DbStore(db, ctx), tenant != null, tenant != null && SalesOrders.EnabledFor(db, tenant), body, DateTime.Today);
            WriteHistory(db, tenant, result);
        }
        catch (Exception ex)
        {

            App.Log.Error($"OrderImport: tenant {tenant?.Code ?? "-"}: the import failed", ex);
            result = new Result { Success = false, Error = ErrFailed, Message = App.Translations.SalesOrders.ImportFailed };
        }
        App.Log.Info($"OrderImport: tenant {tenant?.Code ?? "-"}: {Outcome(result)}");
        return result;
    }

    internal static string Outcome(Result result)
        => result == null ? "" : result.Success
            ? $"{result.Status} {result.OrderNumber}, lines {result.Lines}, unmatched {result.Unmatched.Count}"
            : $"refused {result.Error}";

    private static void WriteHistory(AppDatabase db, Tenant tenant, Result result)
    {
        try
        {

            if (db == null || tenant == null) return;
            var message = result.Message ?? "";
            db.WebhookHistorySet.Add(new WebhookHistory
            {
                Source = HistorySource,
                ExternalId = result.ExternalId ?? "",
                EventType = HistoryEvent,
                Name = message.Length > 200 ? message.Substring(0, 200) : message,
                Payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["success"] = result.Success, ["message"] = message, ["result"] = result.ToJson() }),
                ClientReferenceId = result.OrderNumber ?? "",
                MeetingId = "",
                Participants = "",
                ReceivedAt = DateTime.Now,
                State = result.Success ? "OK" : WebhookLog.Error(result.Error),
                Tenant = tenant,
            });
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"OrderImport: could not write the import into WebhookHistory: {ex.Message}");
        }
    }

    internal static Result Run(IStore store, bool viaToken, bool moduleOn, string body, DateTime today)
    {
        try
        {
            if (!viaToken)
                throw new Refused(ErrNoToken, App.Translations.SalesOrders.ImportNeedsToken);
            if (!moduleOn)
                throw new Refused(ErrModuleOff, App.Translations.SalesOrders.ImportModuleOff);
            return Import(store, Parse(body, today));
        }
        catch (Refused refused)
        {
            return refused.ToResult();
        }
    }

    internal static Result Import(IStore store, Request r)
    {
        try
        {
            return ImportChecked(store, r);
        }
        catch (Refused refused)
        {

            var result = refused.ToResult();
            result.ExternalId = r.ExternalId;
            return result;
        }
    }

    private static Result ImportChecked(IStore store, Request r)
    {
        var partners = Partners(store, r);

        var existing = store.OrdersByExternalId(r.ExternalId);
        if (existing.Count > 1)
            throw new Refused(ErrSeveralOrders, Texts.Format(App.Translations.SalesOrders.ImportSeveralOrders, existing.Count,
                string.Join(", ", existing.Select(o => o.Number ?? "").OrderBy(n => n, StringComparer.Ordinal).Take(MaxCandidates))));
        var order = existing.FirstOrDefault();

        Deal deal;
        if (order != null)
        {

            deal = order.Deal;
            if (deal == null || !partners.Any(p => Same(p, deal.Company))
                || (r.DealNumber.Length > 0 && !string.Equals((deal.DealNumber ?? "").Trim(), r.DealNumber, StringComparison.OrdinalIgnoreCase)))
                throw OnOtherDeal(order);
        }
        else if (r.DealNumber.Length > 0)
        {
            deal = DealByNumber(store, r.DealNumber, partners);
        }
        else
        {
            deal = OnlyWonDeal(store, partners);
        }

        var codes = r.Lines.Select(l => l.Code).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var planned = Plan(r.Lines, store.ItemsOf(deal), codes.Count == 0 ? new List<PriceItem>() : store.PriceItemsByErpId(codes), deal);
        var total = CheckedTotal(planned);

        string status;
        if (order == null)
        {
            order = store.Create(deal, r.Kind, r.Date, r.ExternalId);
            foreach (var line in planned)
                store.AddLine(order, line);
            store.Save(order);
            status = Created;
        }
        else
        {
            status = Update(store, order, r, planned) ? Updated : Unchanged;
        }

        var result = new Result
        {
            Success = true,
            Status = status,
            OrderNumber = order.Number ?? "",
            ExternalId = r.ExternalId,
            DealNumber = deal.DealNumber ?? "",
            Kind = r.Kind?.Code ?? "",
            Date = r.Date,
            Total = total,
            Lines = planned.Count,
            OnDeal = planned.Count(l => l.Match == LineMatch.DealItem),
            InPriceList = planned.Count(l => l.Match == LineMatch.PriceItem),
        };
        result.Unmatched.AddRange(planned.Where(l => l.Match == LineMatch.None).Select(l => new UnmatchedLine
        {
            Index = l.Index,
            Code = l.Code,
            Name = l.Name,
            Reason = l.Code.Length > 0 ? ReasonUnknownCode : ReasonNoCode,
        }));
        var pattern = status == Created ? App.Translations.SalesOrders.ImportCreated
            : status == Updated ? App.Translations.SalesOrders.ImportUpdated
            : App.Translations.SalesOrders.ImportUnchanged;
        result.Message = Texts.Format(pattern, result.OrderNumber, Label(deal));
        if (result.Unmatched.Count > 0)
            result.Message += " " + Texts.Format(App.Translations.SalesOrders.ImportUnmatched, string.Join(", ",
                result.Unmatched.Take(MaxCandidates).Select(u => $"{u.Index + 1} ({(u.Code.Length > 0 ? u.Code : u.Name)})"))
                + (result.Unmatched.Count > MaxCandidates ? ", …" : ""));
        return result;
    }

    private static bool Update(IStore store, SalesOrder order, Request r, List<PlannedLine> planned)
    {
        var changed = false;
        if (order.OrderDate.Date != r.Date)
        {
            order.OrderDate = r.Date;
            changed = true;
        }
        if (order.Kind != r.Kind)
        {
            order.Kind = r.Kind;
            changed = true;
        }
        if (order.Source != OrderSource.API)
        {
            order.Source = OrderSource.API;
            changed = true;
        }

        var current = store.LinesOf(order);
        var kept = new HashSet<SalesOrderLine>(ReferenceEqualityComparer.Instance);
        var missing = new List<PlannedLine>();
        foreach (var line in planned)
        {
            var same = current.FirstOrDefault(c => !kept.Contains(c) && SameLine(c, line));
            if (same != null)
                kept.Add(same);
            else
                missing.Add(line);
        }
        foreach (var line in current.Where(c => !kept.Contains(c)).ToList())
        {
            store.Remove(line);
            changed = true;
        }
        foreach (var line in missing)
        {
            store.AddLine(order, line);
            changed = true;
        }
        if (changed)
            store.Save(order);
        return changed;
    }

    private static bool SameLine(SalesOrderLine saved, PlannedLine line)
        => SameOrNone(saved.DealItem, line.Item)
            && SameOrNone(saved.Product, line.Product)
            && string.Equals(saved.Name ?? "", line.Name, StringComparison.Ordinal)
            && string.Equals(saved.Unit ?? "", line.Unit, StringComparison.Ordinal)
            && Rounded(saved.Count) == line.Count
            && Rounded(saved.Price) == line.Price;

    private static List<Company> Partners(IStore store, Request r)
    {
        var found = r.PartnerErpId.Length > 0 ? store.CompaniesByErpId(r.PartnerErpId) : new List<Company>();
        if (found.Count == 0 && r.PartnerIco.Length > 0)
            found = store.CompaniesByIco(r.PartnerIco);
        if (found.Count == 0)
            throw new Refused(ErrPartnerNotFound, App.Translations.SalesOrders.ImportPartnerNotFound);
        return found;
    }

    private static Deal DealByNumber(IStore store, string number, List<Company> partners)
    {
        var deals = store.DealsByNumber(number);
        if (deals.Count == 0)
            throw new Refused(ErrDealNotFound, Texts.Format(App.Translations.SalesOrders.ImportDealNotFound, number));
        var ofPartner = deals.Where(d => partners.Any(p => Same(p, d.Company))).ToList();
        if (ofPartner.Count == 0)
            throw new Refused(ErrDealOtherPartner, Texts.Format(App.Translations.SalesOrders.ImportDealOtherPartner, number));
        var won = ofPartner.Where(SalesOrders.CanAddTo).ToList();
        if (won.Count == 0)
            throw new Refused(ErrDealNotWon, Texts.Format(App.Translations.SalesOrders.ImportDealNotWon, number));
        if (won.Count > 1)
            throw Several(won);
        return won[0];
    }

    private static Deal OnlyWonDeal(IStore store, List<Company> partners)
    {
        var won = store.WonDealsOf(partners).Where(SalesOrders.CanAddTo).ToList();
        if (won.Count == 0)
            throw new Refused(ErrNoWonDeal, App.Translations.SalesOrders.ImportNoWonDeal);
        if (won.Count > 1)
            throw Several(won);
        return won[0];
    }

    private static Refused Several(List<Deal> won)
    {
        var shown = won.OrderBy(d => d.DealNumber ?? "", StringComparer.Ordinal).ThenBy(d => d.Name ?? "", StringComparer.Ordinal).Take(MaxCandidates).ToList();
        var refused = new Refused(ErrSeveralDeals, Texts.Format(App.Translations.SalesOrders.ImportSeveralDeals, won.Count,
            string.Join(", ", shown.Select(Label)) + (won.Count > shown.Count ? ", …" : ""), "dealNumber"), "dealNumber")
        {
            CandidatesTotal = won.Count,
        };
        refused.Candidates.AddRange(shown.Select(d => new Candidate { DealNumber = d.DealNumber ?? "", Name = d.Name ?? "" }));
        return refused;
    }

    private static Refused OnOtherDeal(SalesOrder order)
        => new Refused(ErrOrderOtherDeal, Texts.Format(App.Translations.SalesOrders.ImportOrderOtherDeal, order.Number ?? "", Label(order.Deal)));

    private static string Label(Deal deal)
    {
        var number = (deal?.DealNumber ?? "").Trim();
        var name = (deal?.Name ?? "").Trim();
        return number.Length == 0 ? name : name.Length == 0 ? number : $"{number} ({name})";
    }

    internal static List<PlannedLine> Plan(IReadOnlyList<RequestLine> lines, IReadOnlyList<DealItem> items, IReadOnlyList<PriceItem> catalogue, Deal deal)
    {
        var planned = new List<PlannedLine>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            DealItem item = null;
            PriceItem row = null;
            if (line.Code.Length > 0)
            {
                item = items.Where(x => SameCode(x.PriceItem?.ErpId, line.Code)).OrderBy(x => x.Order).FirstOrDefault();
                if (item == null)
                    row = catalogue.Where(x => SameCode(x.ErpId, line.Code))

                        .OrderByDescending(x => Same(x.PriceTier, deal?.PriceTier))
                        .ThenBy(x => x.Order).ThenBy(x => x.Name ?? "", StringComparer.Ordinal).FirstOrDefault();
            }
            if (item == null && row == null && line.Name.Length > 0)

                item = SalesOrders.Match(items, new OrderReadingUtils.Line { Offered = line.Name, Name = "" });

            var plan = new PlannedLine { Index = i, Code = line.Code, Count = line.Count };
            if (item != null)
            {

                plan.Match = LineMatch.DealItem;
                plan.Item = item;
                plan.Product = SalesOrders.ProductOf(item);
                plan.Name = item.Name ?? "";
                plan.Unit = item.Unit ?? "";
                plan.Price = Rounded(line.Price ?? item.Price);
            }
            else if (row != null)
            {
                plan.Match = LineMatch.PriceItem;
                plan.Product = row.Product ?? row.PriceTier?.Product;
                plan.Name = string.IsNullOrWhiteSpace(row.Name) ? (line.Name.Length > 0 ? line.Name : line.Code) : row.Name;
                plan.Unit = row.Unit ?? "";
                plan.Price = Rounded(line.Price ?? row.Price);
            }
            else
            {
                plan.Match = LineMatch.None;
                plan.Name = line.Name.Length > 0 ? line.Name : line.Code;
                plan.Price = Rounded(line.Price ?? 0m);
            }
            planned.Add(plan);
        }
        return planned;
    }

    internal static decimal CheckedTotal(IReadOnlyList<PlannedLine> planned)
    {
        decimal sum = 0m;
        decimal absSum = 0m;
        for (var i = 0; i < planned.Count; i++)
        {
            var l = planned[i];
            var absPrice = Math.Abs(l.Price);
            if (l.Count > 0m && absPrice > MaxOrderTotal / l.Count)
                throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportTotalOverflow, Plain(MaxOrderTotal)), $"lines[{i}]");
            var lineTotal = l.Price * l.Count;
            absSum += Math.Abs(lineTotal);
            if (absSum > MaxOrderTotal)
                throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportTotalOverflow, Plain(MaxOrderTotal)), "lines");
            sum += lineTotal;
        }
        return sum;
    }

    private static bool SameCode(string a, string b)
        => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Same(IEntity a, IEntity b)
        => a != null && b != null && (ReferenceEquals(a, b) || (a.Id != Guid.Empty && a.Id == b.Id));

    private static bool SameOrNone(IEntity a, IEntity b) => (a == null && b == null) || Same(a, b);

    private static decimal Rounded(decimal value) => Math.Round(value, Decimals, MidpointRounding.AwayFromZero);

    internal static string Compact(string value)
        => new string((value ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();

    internal static Request Parse(string body, DateTime today)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new Refused(ErrInvalidJson, App.Translations.SalesOrders.ImportNoBody);
        if (body.Length > MaxBodyLength)
            throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportTooLarge, MaxBodyLength));

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException ex)
        {
            throw new Refused(ErrInvalidJson, Texts.Format(App.Translations.SalesOrders.ImportNotJson, ex.Message));
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new Refused(ErrInvalidJson, App.Translations.SalesOrders.ImportNoBody);

            var request = new Request
            {
                ExternalId = Key(root, "externalId", "externalId", required: true),
                PartnerIco = Key(root, "partnerIco", "partnerIco"),
                PartnerErpId = Key(root, "partnerErpId", "partnerErpId"),
                DealNumber = Key(root, "dealNumber", "dealNumber"),
            };
            if (request.PartnerIco.Length == 0 && request.PartnerErpId.Length == 0)
                throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportNoPartner, "partnerIco", "partnerErpId"), "partnerIco");
            request.Kind = KindOf(root);
            request.Date = DateOf(root, today);

            if (!root.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array
                || lines.GetArrayLength() == 0 || lines.GetArrayLength() > MaxLines)
                throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportLinesCount, MaxLines), "lines");
            var index = 0;
            foreach (var element in lines.EnumerateArray())
            {
                var at = $"lines[{index}]";
                if (element.ValueKind != JsonValueKind.Object)
                    throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportLineNoItem, index + 1), at);
                var line = new RequestLine
                {
                    Code = Key(element, "code", at + ".code"),
                    Name = Text(element, "name", at + ".name", MaxNameLength, false),
                };
                if (line.Code.Length == 0 && line.Name.Length == 0)
                    throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportLineNoItem, index + 1), at + ".code");

                line.Count = CountOf(element, at + ".count");
                var price = Number(element, "price", at + ".price", -MaxPrice, MaxPrice);
                line.Price = price.HasValue ? Rounded(price.Value) : (decimal?)null;
                request.Lines.Add(line);
                index++;
            }
            return request;
        }
    }

    private static string Key(JsonElement owner, string name, string field, bool required = false)
        => Text(owner, name, field, MaxKeyLength, required);

    private static string Text(JsonElement owner, string name, string field, int max, bool required)
    {
        var text = "";
        if (owner.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind == JsonValueKind.String)
                text = (value.GetString() ?? "").Trim();
            else if (value.ValueKind == JsonValueKind.Number && value.GetRawText().All(char.IsDigit))
                text = value.GetRawText();
            else
                throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportFieldText, field, max), field);
            if (text.Length > max || text.Any(char.IsControl))
                throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportFieldText, field, max), field);
        }
        if (required && text.Length == 0)
            throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportFieldRequired, field), field);
        return text;
    }

    private static decimal? Number(JsonElement owner, string name, string field, decimal min, decimal max)
    {
        if (!owner.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number) || number < min || number > max)
            throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportFieldNumber, field, Plain(min), Plain(max)), field);
        return number;
    }

    private static decimal CountOf(JsonElement line, string field)
    {
        if (line.TryGetProperty("count", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            var count = Rounded(number);
            if (count > 0m && count <= MaxCount)
                return count;
        }
        throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportCountInvalid, field, Plain(MaxCount)), field);
    }

    private static OrderKind KindOf(JsonElement root)
    {
        if (!root.TryGetProperty("kind", out var value) || value.ValueKind == JsonValueKind.Null)
            return OrderKind.ORDER;
        var code = value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim().ToUpperInvariant() : null;
        if (code == "" || code == "ORDER") return OrderKind.ORDER;
        if (code == "SERVICE") return OrderKind.SERVICE;
        throw new Refused(ErrInvalidRequest, App.Translations.SalesOrders.ImportKindUnknown, "kind");
    }

    private static DateTime DateOf(JsonElement root, DateTime today)
    {
        var last = today.Date.AddDays(MaxDaysAhead);
        var text = root.TryGetProperty("date", out var value) && value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim() : "";
        if ((text.Length == 10 || (text.Length > 10 && text[10] == 'T'))
            && DateTime.TryParseExact(text.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date >= MinDate && date <= last)
            return date.Date;
        throw new Refused(ErrInvalidRequest, Texts.Format(App.Translations.SalesOrders.ImportDateInvalid,
            MinDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), "date");
    }

    private static string Plain(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    internal sealed class DbStore : IStore
    {
        private readonly AppDatabase db;
        private readonly IBusinessContext ctx;

        public DbStore(AppDatabase db, IBusinessContext ctx)
        {
            this.db = db;
            this.ctx = ctx;
        }

        public List<Company> CompaniesByErpId(string erpId)
            => Scope.CompaniesOfTenant(db.CompanySet, db, ctx).Where(c => c.ErpId == erpId).ToList();

        public List<Company> CompaniesByIco(string ico)
        {
            var compact = Compact(ico);
            var exact = Scope.CompaniesOfTenant(db.CompanySet, db, ctx).Where(c => c.ICO == ico || c.ICO == compact).ToList();
            if (exact.Count > 0)
                return exact;

            var ids = Scope.CompaniesOfTenant(db.CompanySet, db, ctx).Where(c => c.ICO != "").Select(c => new { c.Id, c.ICO }).ToList()
                .Where(x => Compact(x.ICO) == compact).Select(x => x.Id).ToList();
            return ids.Count == 0 ? exact : Scope.CompaniesOfTenant(db.CompanySet, db, ctx).Where(c => ids.Contains(c.Id)).ToList();
        }

        public List<Deal> DealsByNumber(string number)
        {
            var exact = Scope.DealsOfTenant(db.DealSet, db, ctx).Where(d => d.DealNumber == number).ToList();
            if (exact.Count > 0)
                return exact;
            var ids = Scope.DealsOfTenant(db.DealSet, db, ctx).Where(d => d.DealNumber != "").Select(d => new { d.Id, d.DealNumber }).ToList()
                .Where(x => string.Equals((x.DealNumber ?? "").Trim(), number, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Id).ToList();
            return ids.Count == 0 ? exact : Scope.DealsOfTenant(db.DealSet, db, ctx).Where(d => ids.Contains(d.Id)).ToList();
        }

        public List<Deal> WonDealsOf(IReadOnlyList<Company> partners)
        {
            var ids = partners.Select(p => p.Id).ToList();
            return Scope.DealsOfTenant(db.DealSet, db, ctx)
                .Where(d => d.DealStage == DealStage._7WON && d.Company != null && ids.Contains(d.Company.Id)).ToList();
        }

        public List<SalesOrder> OrdersByExternalId(string externalId)
            => Scope.Owned(db.SalesOrderSet, db, ctx).Where(o => o.ExternalId == externalId).ToList();

        public List<DealItem> ItemsOf(Deal deal)
            => db.DealItemSet.Where(i => i.Deal == deal).ToList();

        public List<PriceItem> PriceItemsByErpId(IReadOnlyList<string> codes)
        {
            var wanted = new HashSet<string>(codes.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
            var ids = Scope.PriceItems(db.PriceItemSet, db, ctx).Where(p => p.ErpId != "").Select(p => new { p.Id, p.ErpId }).ToList()
                .Where(x => wanted.Contains((x.ErpId ?? "").Trim())).Select(x => x.Id).ToList();
            return ids.Count == 0 ? new List<PriceItem>() : Scope.PriceItems(db.PriceItemSet, db, ctx).Where(p => ids.Contains(p.Id)).ToList();
        }

        public List<SalesOrderLine> LinesOf(SalesOrder order)
            => db.SalesOrderLineSet.Where(l => l.SalesOrder == order).ToList();

        public SalesOrder Create(Deal deal, OrderKind kind, DateTime day, string externalId)
            => SalesOrders.Create(db, deal, kind, day, null, null, null, "", OrderSource.API, externalId, save: false);

        public SalesOrderLine AddLine(SalesOrder order, PlannedLine line)
        {
            var saved = SalesOrders.AddLine(db, order, line.Item, line.Count, line.Price, line.Name, line.Unit);

            if (line.Item == null)
                saved.Product = line.Product;
            return saved;
        }

        public void Remove(SalesOrderLine line) => db.SalesOrderLineSet.Delete(line);

        public void Save(SalesOrder order)
        {

            db.SaveChangesWithoutEventPropagation();
            if (order != null)
            {
                SalesOrders.SyncUnits(db, order);
                var deal = order.Deal;
                if (deal != null)
                {
                    var before = deal.Value;
                    var after = DealUtils.DealValueUtils.Recalculate(db, deal);
                    if (before != after)
                        db.SaveChangesWithoutEventPropagation();
                }
            }
        }
    }
}
