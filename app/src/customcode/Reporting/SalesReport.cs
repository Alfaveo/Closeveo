namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

public static class SalesReport
{

    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);

    public const int MaxReasonLength = 300;

    public sealed class OwnerRow
    {
        public int Calls, Offers, Won, Lost, Active, NoNextStep, PlannedNextWeek, MovesForward;

        public decimal EvidenceShare;
        public decimal Weighted;
        public string WeightedText = "0";
    }

    public sealed class View
    {
        public DateTime From, To, PrevFrom, PrevTo;
        public string PeriodLabel = "", PrevLabel = "";
        public string Currency = "";

        public decimal WonValue, PrevWonValue;
        public int WonCount, PrevWonCount, LostCount, NewCustomers;

        public int WinRate;
        public string WonOther = "";
        public bool HasPlan;
        public int PlanPct;
        public string PlanLabel = "";
        public decimal PlanTarget, PlanWon;

        public decimal Commit, Probable, Early;

        public decimal Weighted;
        public string WeightedOther = "";

        public decimal WeightedEvidence;
        public string WeightedEvidenceOther = "";
        public int Active, NoNextStep, Overdue;

        public List<Guid> Red = new List<Guid>();
        public Dictionary<Guid, string> RedWhy = new Dictionary<Guid, string>();

        public Dictionary<Guid, OwnerRow> Owners = new Dictionary<Guid, OwnerRow>();
        public List<Guid> OwnerOrder = new List<Guid>();
        public int Unassigned;

        public string NextWeekLabel = "", LastWeekLabel = "";
        public List<Guid> NextWeek = new List<Guid>();
        public List<Guid> LastWeekDeals = new List<Guid>();
        public HashSet<Guid> LastWeekWonIds = new HashSet<Guid>();
        public HashSet<Guid> NewCustomer = new HashSet<Guid>();
        public int LastWeekWon, LastWeekLost;

        public List<Guid> Lost = new List<Guid>();
        public Dictionary<Guid, DateTime> LostAt = new Dictionary<Guid, DateTime>();
        public Dictionary<Guid, string> LostCategory = new Dictionary<Guid, string>();

        public List<(string Name, decimal Value)> WonByMonth = new List<(string, decimal)>();
        public List<(string Name, decimal A, decimal B)> WonLostByOwner = new List<(string, decimal, decimal)>();
        public List<(string Name, decimal Value)> LossReasons = new List<(string, decimal)>();
        public List<(string Name, decimal A, decimal B)> PipelineByStage = new List<(string, decimal, decimal)>();
        public List<(string Name, decimal Value)> ConversionByStage = new List<(string, decimal)>();
        public List<(string Name, decimal A, decimal B)> PlanByMonth = new List<(string, decimal, decimal)>();
        public bool AnyMonthPlan;

        public List<KpiUtils.SourceResult> Sources = new List<KpiUtils.SourceResult>();

        public bool WholeHistory;

        public bool PickedWeek;
    }

    private sealed class Slot
    {
        public readonly object Gate = new object();
        public DateTime At;
        public View Value;
    }

    private static readonly ConcurrentDictionary<string, Slot> Cache = new ConcurrentDictionary<string, Slot>();

    public static View Of(AppDatabase db, IBusinessContext ctx, Product product, AppUser owner, Territory territory,
        DateTime? from, DateTime? to, DateTime? week = null, DealKind dealKind = null, bool includeAllKinds = false)
    {

        var tenant = TenantContext.OfRequest(db, ctx);
        var effectiveKind = includeAllKinds ? null : dealKind;
        var defaultToNewBusiness = effectiveKind == null && !includeAllKinds;
        var key = string.Join("|",
            ctx?.User?.Id.ToString() ?? "",
            tenant?.Id.ToString() ?? "",
            product?.Id.ToString() ?? "",
            owner?.Id.ToString() ?? "",
            territory?.Id.ToString() ?? "",
            from?.Ticks.ToString() ?? "",
            to?.Ticks.ToString() ?? "",
            week?.Date.Ticks.ToString() ?? "",
            effectiveKind?.Id.ToString() ?? "",
            includeAllKinds ? "all" : "nb",
            DateTime.Today.Ticks.ToString(),
            System.Globalization.CultureInfo.CurrentUICulture.Name);

        var slot = Cache.GetOrAdd(key, _ => new Slot());
        lock (slot.Gate)
        {
            if (slot.Value != null && DateTime.UtcNow - slot.At < Keep)
                return slot.Value;

            var model = KpiUtils.Compute(db, new KpiUtils.KpiFilter
            {
                Product = product,
                Owner = owner,
                Territory = territory,
                From = from,
                To = to,
                Week = week,
                Tenant = tenant,
                DealKind = effectiveKind,
                DefaultToNewBusiness = defaultToNewBusiness,
            });
            slot.Value = Build(model);
            slot.At = DateTime.UtcNow;
        }
        Sweep();
        return slot.Value;
    }

    private static void Sweep()
    {
        if (Cache.Count < 200)
            return;
        var now = DateTime.UtcNow;
        foreach (var kv in Cache)
            if (kv.Value.Value != null && now - kv.Value.At > Keep)
                Cache.TryRemove(kv.Key, out _);
    }

    public static View Build(KpiUtils.KpiModel m)
    {
        var c = m.CompanyCurrency;
        var v = new View
        {
            From = m.Period.From,
            To = m.Period.To,
            PrevFrom = m.Previous.From,
            PrevTo = m.Previous.To,
            PeriodLabel = m.Period.Label,
            PrevLabel = m.Previous.Label,
            Currency = c,
            WonValue = In(m.Period.WonValueByCurrency, c),
            PrevWonValue = In(m.Previous.WonValueByCurrency, c),
            WonCount = m.Period.DealsWon,
            PrevWonCount = m.Previous.DealsWon,
            WonOther = KpiHtmlUtils.OtherCurrencies(m.Period.WonValueByCurrency, c),
            Weighted = In(m.Now.WeightedPipelineByCurrency, c),
            WeightedOther = KpiHtmlUtils.OtherCurrencies(m.Now.WeightedPipelineByCurrency, c),
            WeightedEvidence = In(m.Now.WeightedWithEvidenceByCurrency, c),
            WeightedEvidenceOther = KpiHtmlUtils.OtherCurrencies(m.Now.WeightedWithEvidenceByCurrency, c),
            LostCount = m.Period.DealsLost,
            NewCustomers = m.NewCustomersInPeriod,
            WinRate = KpiHtmlUtils.Pct(m.Period.DealsWon, m.Period.DealsWon + m.Period.DealsLost),
            Active = m.Now.DealsActive,
            NoNextStep = m.Now.DealsWithoutNextStep,
            Overdue = m.Now.ActivitiesOverdue,
            Unassigned = m.UnassignedActiveDeals,
            NextWeekLabel = ReportPeriod.Label(m.NextWeekFrom, m.NextWeekTo),
            LastWeekLabel = ReportPeriod.Label(m.LastWeekFrom, m.LastWeekTo),
            LastWeekWon = m.LastWeekWon.Count,
            LastWeekLost = m.LastWeekLost.Count,
            WholeHistory = m.WholeHistory,
            PickedWeek = m.PickedWeek,
            Sources = m.Period.Sources,
        };

        var plan = m.Forecasts.FirstOrDefault(f => f.Currency == c && f.HasTarget && f.Target > 0m);
        if (plan != null)
        {
            v.HasPlan = true;
            v.PlanPct = KpiHtmlUtils.Pct(plan.Won, plan.Target);
            v.PlanLabel = ReportPeriod.Label(plan.TargetFrom, plan.TargetTo);
            v.PlanTarget = Math.Round(plan.Target);
            v.PlanWon = Math.Round(plan.Won);
        }
        var outlook = m.Forecasts.FirstOrDefault(f => f.Currency == c);
        if (outlook != null)
        {
            v.Commit = Math.Round(outlook.Commit);
            v.Probable = Math.Round(outlook.Probable);
            v.Early = Math.Round(outlook.Early);
        }

        foreach (var h in m.Now.Red)
        {
            v.Red.Add(h.Deal.Id);
            v.RedWhy[h.Deal.Id] = string.Join(", ", h.Reasons);
        }

        foreach (var r in m.Owners.Where(o => o.OwnerId.HasValue))
        {
            v.OwnerOrder.Add(r.OwnerId.Value);
            v.Owners[r.OwnerId.Value] = new OwnerRow
            {
                Calls = r.CallsDone,
                Offers = r.OffersIssued,
                Won = r.DealsWon,
                Lost = r.DealsLost,
                Active = r.DealsActive,
                NoNextStep = r.DealsWithoutNextStep,
                PlannedNextWeek = r.PlannedNextWeek,
                MovesForward = r.StageMovesForward,
                EvidenceShare = r.EvidenceShare,
                Weighted = In(r.WeightedPipelineByCurrency, c),
                WeightedText = KpiHtmlUtils.MoneyByCurrency(r.WeightedPipelineByCurrency, c),
            };
            if (r.DealsWon + r.DealsLost > 0)
                v.WonLostByOwner.Add((r.Label, r.DealsWon, r.DealsLost));
        }

        v.NextWeek = m.NextWeekPlan.Select(a => a.Id).ToList();
        foreach (var d in m.LastWeekWon)
        {
            v.LastWeekDeals.Add(d.Id);
            v.LastWeekWonIds.Add(d.Id);
        }
        foreach (var d in m.LastWeekLost.Where(d => !v.LastWeekWonIds.Contains(d.Id)))
            v.LastWeekDeals.Add(d.Id);
        v.NewCustomer = new HashSet<Guid>(m.NewCustomerDeals);

        foreach (var d in m.LostInPeriod)
        {
            v.Lost.Add(d.Id);
            v.LostAt[d.Id] = m.LostAt.TryGetValue(d.Id, out var at) ? at : DateTime.MinValue;
            v.LostCategory[d.Id] = DealLossGate.CategoryOf(d);
        }
        v.LossReasons = CategoryCounts(v.LostCategory.Values, App.Translations.Reports.NoCategory);

        var won = m.WonInPeriod.Where(x => x.Currency == c).ToList();
        var firstMonth = m.WholeHistory ? (won.Count == 0 ? m.Period.To : won.Min(x => x.At)) : m.Period.From;
        v.WonByMonth = ReportCharts.ByMonth(won, x => x.At, x => x.Value, firstMonth, m.Period.To);

        v.PipelineByStage = m.Now.Funnel.Select(f => (f.Stage, (decimal)f.DealsInStage, In(f.ValueByCurrency, c))).ToList();
        v.ConversionByStage = m.Conversion.Select(r => (r.Stage, r.ConversionShare)).ToList();
        v.PlanByMonth = m.PlanMonths.Select(p => (ReportCharts.MonthLabel(p.Month), p.Plan, Math.Round(p.Won))).ToList();
        v.AnyMonthPlan = m.PlanMonths.Any(p => p.HasPlan);
        return v;
    }

    public static List<(string Name, decimal Value)> CategoryCounts(IEnumerable<string> categories, string none)
        => (categories ?? Enumerable.Empty<string>())
            .GroupBy(x => string.IsNullOrWhiteSpace(x) ? "" : x)
            .OrderBy(g => g.Key == "" ? 1 : 0)
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key == "" ? none : g.Key, (decimal)g.Count()))
            .ToList();

    public static string ResultsCharts(View v)
    {
        var r = App.Translations.Reports;
        return ReportCharts.Grid(
            ReportCharts.Card(MoneyTitle(r.GraphWonByMonth, v.Currency), ReportCharts.Months(v.WonByMonth)),
            ReportCharts.Card(r.GraphWonLostByOwner, ReportCharts.Pairs(v.WonLostByOwner, r.Won, r.Lost)),
            ReportCharts.Card(r.GraphLossReasons, ReportCharts.Stacked(v.LossReasons)));
    }

    public static string SourcesTable(View v)
    {
        var r = App.Translations.Reports;
        if (v.Sources.Count == 0)
            return ReportCharts.Empty();
        var total = new Dictionary<string, decimal>();
        foreach (var x in v.Sources.SelectMany(x => x.WonValueByCurrency))
            total[x.Key] = total.TryGetValue(x.Key, out var sum) ? sum + x.Value : x.Value;

        string[] Cells(string name, int received, int waiting, int qualified, int discarded, int won, Dictionary<string, decimal> value) => new[]
        {
            name, ReportCharts.Number(received), ReportCharts.Number(waiting), ReportCharts.Number(qualified),
            ReportCharts.Number(discarded), ReportCharts.Number(won), SourceMoney(value, v.Currency),
        };
        return ReportCharts.Table(
            new[] { r.Source, r.Inquiries, r.Waiting, r.Qualified, r.Discarded, r.Won, MoneyTitle(r.ValueWon, v.Currency) },
            v.Sources.Select(s => Cells(s.Label, s.Received, s.Waiting, s.Qualified, s.Discarded, s.Won, s.WonValueByCurrency)),
            Cells(r.Total, v.Sources.Sum(s => s.Received), v.Sources.Sum(s => s.Waiting), v.Sources.Sum(s => s.Qualified),
                v.Sources.Sum(s => s.Discarded), v.Sources.Sum(s => s.Won), total));
    }

    private static string SourceMoney(Dictionary<string, decimal> value, string currency)
    {
        var main = KpiHtmlUtils.Money(In(value, currency));
        var other = KpiHtmlUtils.OtherCurrencies(value, currency);
        return other == "" ? main : main + " · + " + other;
    }

    public static string PipelineCharts(View v)
    {
        var r = App.Translations.Reports;
        return ReportCharts.Grid(
            ReportCharts.Card(r.GraphPipelineByStage, ReportCharts.Pairs(v.PipelineByStage, r.DealsCount, MoneyTitle(r.Value, v.Currency), ownScale: true)),
            ReportCharts.Card(Texts.Format(r.GraphConversion, KpiUtils.ConversionMonths), ReportCharts.Bars(v.ConversionByStage, ReportCharts.Percent, 0)));
    }

    public static string PlanCharts(View v)
    {
        var r = App.Translations.Reports;
        var outlook = new List<(string, decimal)> { (r.Commit, v.Commit), (r.Probable, v.Probable), (r.Early, v.Early) };
        return ReportCharts.Grid(
            ReportCharts.Card(MoneyTitle(Texts.Format(r.GraphPlanByMonth, DateTime.Today.Year), v.Currency),
                v.AnyMonthPlan || v.PlanByMonth.Any(x => x.B > 0m) ? ReportCharts.Pairs(v.PlanByMonth, r.Plan, r.Won) : ReportCharts.Empty()),
            ReportCharts.Card(MoneyTitle(r.GraphOutlook, v.Currency), ReportCharts.Stacked(outlook)));
    }

    private static string MoneyTitle(string title, string currency)
        => string.IsNullOrEmpty(currency) ? title : title + " (" + KpiHtmlUtils.ShortCurrency(currency) + ")";

    private static decimal In(Dictionary<string, decimal> byCurrency, string currency)
    {
        if (byCurrency == null || string.IsNullOrEmpty(currency))
            return 0m;
        return byCurrency.TryGetValue(currency, out var value) ? Math.Round(value) : 0m;
    }

    public static string WonCaption(View v)
    {
        var parts = new List<string> { v.PeriodLabel };
        if (v.WonOther != "")
            parts.Add("+ " + v.WonOther);
        if (!v.WholeHistory)
            parts.Add(Texts.Format(App.Translations.Kpi.ComparedWith, v.PrevLabel));
        return string.Join(" · ", parts);
    }

    public static string PlanPctText(View v) => v != null && v.HasPlan ? v.PlanPct + " %" : "-";

    public static string PlanCaption(View v) => v != null && v.HasPlan ? v.PlanLabel : App.Translations.Reports.NoPlan;

    public static string MoneyText(decimal value, string currency)
        => string.IsNullOrEmpty(currency) ? KpiHtmlUtils.Money(value) : KpiHtmlUtils.Money(value) + " " + currency;

    public static string MoneyLabel(string en, string cs, string currency)
    {
        string lang;
        try { lang = App.Translations.Modules.Lang ?? ""; } catch (Exception) { lang = ""; }
        var label = lang == "cs" ? cs : en;
        return string.IsNullOrEmpty(currency) ? label : label + " (" + currency + ")";
    }

    public static string MoneyTotal(decimal value) => KpiHtmlUtils.Money(value);

    public static string PipelineCaption(View v)
        => v.WeightedOther == "" ? App.Translations.Kpi.AsOfToday : App.Translations.Kpi.AsOfToday + " · + " + v.WeightedOther;

    public static string EvidenceCaption(View v)
        => v.WeightedEvidenceOther == "" ? App.Translations.Kpi.WithEvidenceNote : App.Translations.Kpi.WithEvidenceNote + " · + " + v.WeightedEvidenceOther;

    public static OwnerRow Owner(View v, Guid id)
        => v != null && v.Owners.TryGetValue(id, out var row) ? row : new OwnerRow();

    public static string Why(View v, Guid dealId)
        => v != null && v.RedWhy.TryGetValue(dealId, out var why) ? why : "";

    public static bool IsNewCustomer(View v, Guid dealId) => v != null && v.NewCustomer.Contains(dealId);

    public static string Outcome(View v, Guid dealId)
        => v != null && v.LastWeekWonIds.Contains(dealId) ? App.Translations.Kpi.Won : App.Translations.Kpi.OutcomeLost;

    public static string OutcomeText(View v, Guid dealId)
        => IsNewCustomer(v, dealId) ? Outcome(v, dealId) + " · " + App.Translations.Kpi.NewCustomerTag : Outcome(v, dealId);

    public static string LossCategory(View v, Guid dealId)
        => v != null && v.LostCategory.TryGetValue(dealId, out var cat) ? cat : "";

    public static DateTime LostAt(View v, Guid dealId)
        => v != null && v.LostAt.TryGetValue(dealId, out var at) ? at : DateTime.MinValue;

    public static string Reason(Deal d)
    {
        var text = (DealExportUtils.PlainText(d?.ReasonForLossOrWin ?? "") ?? "").Trim();
        return text.Length <= MaxReasonLength ? text : text.Substring(0, MaxReasonLength).TrimEnd() + "...";
    }

    public static string StageName(Deal d)
        => d == null || d.DealStage == null ? "" : StageNames.For(d.Product, d.DealStage);

    public static string CurrencyOf(Deal d)
        => KpiHtmlUtils.ShortCurrency(ProductSettings.CurrencyCode(d?.Product) ?? KpiUtils.NoCurrency);

    public static string Subject(Activity a)
    {
        if (a == null) return "";
        if (a.Deal != null) return a.Deal.Name ?? "";
        return a.Company != null ? a.Company.Name ?? "" : "";
    }

    public static string PlanTitle(View v)
        => v != null && v.PickedWeek ? App.Translations.Kpi.WeekPlanTitle : App.Translations.Kpi.NextWeekPlanTitle;

    public static string ResultsTitle(View v)
        => v != null && v.PickedWeek ? App.Translations.Kpi.WeekResultsTitle : App.Translations.Kpi.LastWeekResultsTitle;

    public static string NothingPlanned(View v)
        => v != null && v.PickedWeek ? App.Translations.Kpi.NothingPlannedWeek : App.Translations.Kpi.NothingPlannedNextWeek;

    public static string NothingClosed(View v)
        => v != null && v.PickedWeek ? App.Translations.Kpi.NothingClosedWeek : App.Translations.Kpi.NothingClosedLastWeek;

    public static List<Deal> Deals(AppDatabase db, List<Guid> ids)
    {
        if (db == null || ids == null || ids.Count == 0)
            return new List<Deal>();
        var rows = db.DealSet.Where(d => ids.Contains(d.Id)).ToList();
        return Ordered(rows, r => r.Id, ids);
    }

    public static List<Activity> Activities(AppDatabase db, List<Guid> ids)
    {
        if (db == null || ids == null || ids.Count == 0)
            return new List<Activity>();
        var rows = db.ActivitySet.Where(a => ids.Contains(a.Id)).ToList();
        return Ordered(rows, r => r.Id, ids);
    }

    public static List<AppUser> People(AppDatabase db, List<Guid> ids)
    {
        if (db == null || ids == null || ids.Count == 0)
            return new List<AppUser>();
        var rows = db.AppUserSet.Where(u => ids.Contains(u.Id)).ToList();
        return Ordered(rows, r => r.Id, ids);
    }

    private static List<T> Ordered<T>(List<T> rows, Func<T, Guid> id, List<Guid> order)
    {
        var rank = new Dictionary<Guid, int>();
        for (var i = 0; i < order.Count; i++)
            if (!rank.ContainsKey(order[i])) rank[order[i]] = i;
        return rows.OrderBy(r => rank.TryGetValue(id(r), out var n) ? n : int.MaxValue).ToList();
    }
}
