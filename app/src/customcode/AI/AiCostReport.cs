namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

public static class AiCostReport
{

    public sealed class Entry
    {
        public DateTime Date;
        public string Model = "";
        public string Provider = "";
        public string Source = "";
        public string ActivityType = "";
        public string Template = "";
        public string Product = "";
        public string User = "";
        public Guid? DealId;
        public string DealName = "";
        public decimal Cost;
        public bool CostKnown;
        public bool Failed;
        public long InputTokens;
        public long OutputTokens;
    }

    public sealed class Line
    {
        public string Key = "";
        public int Calls;
        public int UnknownCost;
        public int Failed;
        public decimal Cost;
        public long InputTokens;
        public long OutputTokens;
        public decimal CostPerCall => Calls == 0 ? 0 : Cost / Calls;
    }

    public static List<Line> Group(IEnumerable<Entry> entries, Func<Entry, string> key, string emptyKey = "(none)")
        => (entries ?? Enumerable.Empty<Entry>())
            .GroupBy(e => string.IsNullOrWhiteSpace(key(e)) ? emptyKey : key(e))
            .Select(g => new Line
            {
                Key = g.Key,
                Calls = g.Count(),
                UnknownCost = g.Count(e => !e.CostKnown),
                Failed = g.Count(e => e.Failed),
                Cost = g.Sum(e => e.Cost),
                InputTokens = g.Sum(e => e.InputTokens),
                OutputTokens = g.Sum(e => e.OutputTokens),
            })
            .OrderByDescending(l => l.Cost)
            .ThenByDescending(l => l.Calls)
            .ToList();

    public static List<Entry> Load(IQueryable<AiUsage> usage, DateTime from, Deal deal = null)
    {
        var query = usage.Where(u => u.DateCreated >= from);
        if (deal != null)
            query = query.Where(u => u.Deal == deal);
        return query.ToList().Select(ToEntry).ToList();
    }

    private static Entry ToEntry(AiUsage u) => new Entry
    {
        Date = u.DateCreated,
        Model = u.Model ?? "",
        Provider = u.Provider ?? "",
        Source = u.Source ?? "",
        ActivityType = u.ActivityType ?? "",
        Template = u.DefaultActivity?.Name ?? "",
        Product = ProductFamilyUtils.Root(u.Product)?.Name ?? "",
        User = u.AppUser?.Name ?? "",
        DealId = u.Deal?.Id,
        DealName = u.Deal == null ? "" : $"{u.Deal.DealNumber} {u.Deal.Name}".Trim(),
        Cost = u.CostUsd,
        CostKnown = u.CostKnown,
        Failed = u.Failed,
        InputTokens = u.InputTokens,
        OutputTokens = u.OutputTokens,
    };

    private const string Style =
        "<style>.aic{font-size:13px;line-height:1.45}.aic h4{margin:16px 0 6px;font-size:14px}.aic table{border-collapse:collapse;width:100%;margin-bottom:6px}"
        + ".aic th,.aic td{border-bottom:1px solid rgba(128,128,128,.25);padding:4px 8px;text-align:left;vertical-align:top}"
        + ".aic td.n,.aic th.n{text-align:right;white-space:nowrap}.aic th{font-weight:600;opacity:.75}.aic .muted{opacity:.65}"
        + ".aic .big{font-size:20px;font-weight:600}.aic .grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(340px,1fr));gap:0 24px}</style>";

    public const int DefaultDays = 30;

    public sealed class View
    {
        public DateTime From, To;
        public decimal Total, OnDeals;
        public int Calls, Unpriced;
        public List<(string Name, decimal Value)> ByMonth = new List<(string, decimal)>();
        public List<(string Name, decimal Value)> ByModel = new List<(string, decimal)>();
        public List<(string Name, decimal Value)> ByType = new List<(string, decimal)>();

        public List<Guid> Deals = new List<Guid>();
        public Dictionary<Guid, Line> DealLines = new Dictionary<Guid, Line>();

        public List<Guid> PromptRows = new List<Guid>();
        public Dictionary<Guid, Line> PromptLines = new Dictionary<Guid, Line>();
        public decimal Other => Total - OnDeals;
    }

    public static (DateTime From, DateTime To) Window(DateTime? from, DateTime? to, DateTime today)
    {
        var end = (to ?? today).Date.AddDays(1).AddTicks(-1);
        var start = (from ?? today.AddDays(-DefaultDays)).Date;
        return start > end ? (end.Date, start.AddDays(1).AddTicks(-1)) : (start, end);
    }

    public static View Build(List<Entry> entries, List<Guid> ids, DateTime from, DateTime to)
    {
        var t = App.Translations.AiCost;
        var v = new View { From = from, To = to };
        entries = entries ?? new List<Entry>();
        v.Total = entries.Sum(e => e.Cost);
        v.Calls = entries.Count;
        v.Unpriced = entries.Count(e => !e.CostKnown);
        v.OnDeals = entries.Where(e => e.DealId.HasValue).Sum(e => e.Cost);
        v.ByMonth = ReportCharts.ByMonth(entries, e => e.Date, e => e.Cost, from, to);
        v.ByModel = Group(entries, e => e.Model, t.None).Select(l => (l.Key, l.Cost)).ToList();
        v.ByType = Group(entries, e => e.ActivityType, t.NotOnActivity).Select(l => (l.Key, l.Cost)).ToList();
        foreach (var l in Group(entries.Where(e => e.DealId.HasValue), e => e.DealId.Value.ToString()))
        {
            var id = Guid.Parse(l.Key);
            v.Deals.Add(id);
            v.DealLines[id] = l;
        }
        var first = new Dictionary<string, Guid>();
        for (var i = 0; i < entries.Count && ids != null && i < ids.Count; i++)
        {
            var key = PromptKey(entries[i].Source);
            if (!first.ContainsKey(key)) first[key] = ids[i];
        }
        foreach (var l in Group(entries, e => PromptKey(e.Source)))
            if (first.TryGetValue(l.Key, out var id))
            {
                v.PromptRows.Add(id);
                v.PromptLines[id] = l;
            }
        return v;
    }

    public static string PromptKey(string source) => string.IsNullOrWhiteSpace(source) ? App.Translations.AiCost.Unknown : source;

    private sealed class Slot
    {
        public readonly object Gate = new object();
        public DateTime At;
        public View Value;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Slot> Cache = new System.Collections.Concurrent.ConcurrentDictionary<string, Slot>();
    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);

    public static View Of(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to)
    {

        if (db == null || ctx?.User == null)
            return Read(db, ctx, from, to);
        var memo = ViewsOfRequest.GetOrCreateValue(db);
        var key = string.Join("|", ctx.User.Id, from?.Ticks, to?.Ticks, CultureInfo.CurrentUICulture.Name);
        if (memo.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TenantContext.RequestKeep)
            return hit.View;
        var view = Read(db, ctx, from, to);
        memo[key] = (view, DateTime.UtcNow);
        return view;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<string, (View View, DateTime At)>> ViewsOfRequest
        = new System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<string, (View View, DateTime At)>>();

    private static View Read(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to)
    {
        var all = Operator.SeesAllTenants(db, ctx);
        var tenant = all ? null : TenantContext.Current(db, ctx);
        var (start, end) = Window(from, to, DateTime.Today);
        var key = string.Join("|", ctx?.User?.Id.ToString() ?? "", all ? "*" : tenant?.Id.ToString() ?? "", start.Ticks, end.Ticks, CultureInfo.CurrentUICulture.Name);
        var slot = Cache.GetOrAdd(key, _ => new Slot());
        lock (slot.Gate)
        {
            if (slot.Value == null || DateTime.UtcNow - slot.At > Keep)
            {
                var usage = all ? db.AiUsageSet : Scope.AiUsages(db.AiUsageSet, db, ctx);
                var rows = usage.Where(u => u.DateCreated >= start && u.DateCreated <= end).ToList();
                slot.Value = Build(rows.Select(ToEntry).ToList(), rows.Select(u => u.Id).ToList(), start, end);
                slot.At = DateTime.UtcNow;
            }
        }
        if (Cache.Count > 200)
            foreach (var kv in Cache)
                if (kv.Value.Value != null && DateTime.UtcNow - kv.Value.At > Keep)
                    Cache.TryRemove(kv.Key, out _);
        return slot.Value;
    }

    public static List<Deal> DealsOf(AppDatabase db, IBusinessContext ctx, View v)
    {
        if (v == null || v.Deals.Count == 0) return new List<Deal>();
        var ids = v.Deals;
        var rank = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        return Scope.Deals(db.DealSet, db, ctx).Where(d => ids.Contains(d.Id)).ToList()
            .OrderBy(d => rank.TryGetValue(d.Id, out var n) ? n : int.MaxValue).ToList();
    }

    public static List<AiUsage> PromptRowsOf(AppDatabase db, IBusinessContext ctx, View v)
    {
        if (v == null || v.PromptRows.Count == 0) return new List<AiUsage>();
        var ids = v.PromptRows;
        var rank = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        var set = Operator.SeesAllTenants(db, ctx) ? db.AiUsageSet : Scope.AiUsages(db.AiUsageSet, db, ctx);
        return set.Where(u => ids.Contains(u.Id)).ToList()
            .OrderBy(u => rank.TryGetValue(u.Id, out var n) ? n : int.MaxValue).ToList();
    }

    public static Line DealLine(View v, Guid dealId) => v != null && v.DealLines.TryGetValue(dealId, out var l) ? l : new Line();

    public static Line PromptLine(View v, Guid usageId) => v != null && v.PromptLines.TryGetValue(usageId, out var l) ? l : new Line();

    public static string Charts(View v)
    {
        var t = App.Translations.AiCost;
        return ReportCharts.Grid(
            ReportCharts.Card(t.ByMonth, ReportCharts.Months(v.ByMonth, Usd)),
            ReportCharts.Card(t.ByModel, ReportCharts.Stacked(v.ByModel, Usd)),
            ReportCharts.Card(t.ByActivityType, ReportCharts.Bars(v.ByType, Usd)));
    }

    public static string ForDeal(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return "";
        var entries = Load(db.AiUsageSet, DateTime.MinValue, deal);
        var html = new StringBuilder(Style).Append("<div class=\"aic\">");
        if (entries.Count == 0)
            return html.Append("<p class=\"muted\">" + E(App.Translations.AiCost.NoCallsOnDeal) + "</p></div>").ToString();

        html.Append("<p><span class=\"big\">").Append(Usd(entries.Sum(e => e.Cost))).Append("</span> <span class=\"muted\">")
            .Append(E(Texts.Format(App.Translations.AiCost.DealSummary, entries.Count,
                entries.Min(e => e.Date).ToString("d. M. yyyy", CultureInfo.InvariantCulture)))).Append("</span></p>");
        html.Append("<div class=\"grid\">");
        var t = App.Translations.AiCost;
        Table(html, t.ByActivityType, Group(entries, e => e.ActivityType, t.DealChatAndSummaries), t.Type);
        Table(html, t.ByPrompt, Group(entries, e => e.Source, t.Unknown), t.Prompt);
        Table(html, t.ByModel, Group(entries, e => e.Model, t.None), t.Model);
        html.Append("</div>");
        return html.Append("</div>").ToString();
    }

    public static string DealTotal(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return "";
        var rows = db.AiUsageSet.Where(u => u.Deal == deal).ToList();
        return rows.Count == 0 ? "" : Texts.Format(App.Translations.AiCost.DealTotal, Usd(rows.Sum(r => r.CostUsd)), rows.Count);
    }

    private static void Table(StringBuilder html, string title, List<Line> lines, string keyHeader, int max = 12)
    {
        html.Append("<div><h4>").Append(E(title)).Append("</h4><table><tr><th>").Append(E(keyHeader))
            .Append("</th><th class=\"n\">").Append(E(App.Translations.AiCost.Calls)).Append("</th><th class=\"n\">").Append(E(App.Translations.AiCost.Cost))
            .Append("</th><th class=\"n\">").Append(E(App.Translations.AiCost.PerCall)).Append("</th></tr>");
        foreach (var l in lines.Take(max))
            html.Append("<tr><td>").Append(E(l.Key))
                .Append(l.UnknownCost > 0 ? " <span class=\"muted\">" + E(Texts.Format(App.Translations.AiCost.Unpriced, l.UnknownCost)) + "</span>" : "")
                .Append("</td><td class=\"n\">").Append(l.Calls).Append("</td><td class=\"n\">").Append(Usd(l.Cost))
                .Append("</td><td class=\"n\">").Append(Usd(l.CostPerCall)).Append("</td></tr>");
        if (lines.Count > max)
            html.Append("<tr><td class=\"muted\" colspan=\"4\">")
                .Append(E(Texts.Format(App.Translations.AiCost.AndMore, lines.Count - max, Usd(lines.Skip(max).Sum(l => l.Cost))))).Append("</td></tr>");
        html.Append("</table></div>");
    }

    internal static string Usd(decimal value)
        => "$" + (value >= 1 ? value.ToString("0.00", CultureInfo.InvariantCulture) : value.ToString("0.0000", CultureInfo.InvariantCulture));

    private static string E(string s) => WebUtility.HtmlEncode(s ?? "");
}
