namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;

public static class Retention
{
    public const int HistoryMonths = 24;
    public const int CompareMonths = 6;
    public const decimal DeclineShare = 0.6m;

    public const int LostAfterDays = 180;
    public const int ValueBeforeStopMonths = 12;

    public static bool Enabled(AppDatabase db, IBusinessContext ctx)
    {
        if (!SalesOrders.Enabled(db, ctx)) return false;
        var tenant = TenantContext.Current(db, ctx);
        return tenant != null && tenant.RetentionEnabled;
    }

    public static bool EnabledFor(AppDatabase db, Tenant tenant)
    {
        if (!SalesOrders.EnabledFor(db, tenant)) return false;
        return tenant != null && tenant.RetentionEnabled;
    }

    public static bool Option(AppDatabase db, IBusinessContext ctx)
    {
        var tenant = TenantContext.Current(db, ctx);
        return tenant != null && tenant.RetentionEnabled;
    }

    public sealed class Order
    {
        public DateTime Date;
        public decimal Value;
        public Order() { }
        public Order(DateTime date, decimal value) { Date = date; Value = value; }
    }

    public static double? MedianGapDays(IEnumerable<DateTime> dates)
    {
        var days = (dates ?? Enumerable.Empty<DateTime>()).Select(d => d.Date).Distinct().OrderBy(d => d).ToList();
        if (days.Count < 3) return null;
        var gaps = new List<double>();
        for (var i = 1; i < days.Count; i++)
            gaps.Add((days[i] - days[i - 1]).TotalDays);
        gaps.Sort();
        var n = gaps.Count;
        return n % 2 == 1 ? gaps[n / 2] : (gaps[n / 2 - 1] + gaps[n / 2]) / 2.0;
    }

    public static double SilenceLimit(double medianGap) => Math.Max(1.5 * medianGap, medianGap + 30);

    public static bool IsNotOrdering(double daysSinceLast, double medianGap) => daysSinceLast > SilenceLimit(medianGap);

    public static bool IsDeclining(decimal recent, decimal yearBefore) => yearBefore > 0m && recent < DeclineShare * yearBefore;

    public sealed class Signal
    {
        public bool NotOrdering, Declining;
        public double MedianGap;
        public int DaysSinceLast;
        public decimal Recent, YearBefore;
        public bool Any => NotOrdering || Declining;

        public int Percent => YearBefore <= 0m ? 0 : (int)Math.Round(100m * Recent / YearBefore);
    }

    public static Signal Evaluate(IEnumerable<Order> orders, DateTime today)
    {
        var day = today.Date;
        var list = (orders ?? Enumerable.Empty<Order>()).Where(o => o != null && o.Date.Date <= day).ToList();
        var window = list.Where(o => o.Date.Date > day.AddMonths(-HistoryMonths)).ToList();
        var gap = MedianGapDays(window.Select(o => o.Date));
        if (gap == null) return null;
        var last = window.Max(o => o.Date.Date);
        var s = new Signal
        {
            MedianGap = gap.Value,
            DaysSinceLast = (int)(day - last).TotalDays,
            Recent = Sum(list, day.AddMonths(-CompareMonths), day),
            YearBefore = Sum(list, day.AddMonths(-12 - CompareMonths), day.AddMonths(-12)),
        };
        s.NotOrdering = IsNotOrdering(s.DaysSinceLast, s.MedianGap);
        s.Declining = IsDeclining(s.Recent, s.YearBefore);
        return s;
    }

    private static decimal Sum(List<Order> orders, DateTime from, DateTime to)
        => orders.Where(o => o.Date.Date > from && o.Date.Date <= to).Sum(o => o.Value);

    public static DateTime LostOn(DateTime lastOrder) => lastOrder.Date.AddDays(LostAfterDays + 1);

    public static bool IsLost(DateTime? lastOrder, DateTime today) => lastOrder.HasValue && today.Date >= LostOn(lastOrder.Value);

    public static bool GainedIn(DateTime firstOrder, DateTime from, DateTime to) => firstOrder >= from && firstOrder <= to;

    public static bool LostIn(DateTime lastOrder, DateTime from, DateTime to, DateTime today)
    {
        var on = LostOn(lastOrder);
        return on >= from.Date && on <= to && on <= today.Date;
    }

    public static decimal ValueBeforeStop(IEnumerable<Order> orders)
    {
        var list = (orders ?? Enumerable.Empty<Order>()).ToList();
        if (list.Count == 0) return 0m;
        var last = list.Max(o => o.Date.Date);
        return Sum(list, last.AddMonths(-ValueBeforeStopMonths), last);
    }

    public sealed class Customer
    {
        public Guid CompanyId;
        public string Name = "";
        public List<Order> Orders = new List<Order>();
        public DateTime FirstOrder, LastOrder;
        public decimal ValueBeforeStop;
        public string Currency = "";
        public Guid? SalespersonId;
        public string SalespersonName = "";
        public HashSet<Guid> Territories = new HashSet<Guid>();
    }

    private sealed class Slot
    {
        public readonly object Gate = new object();
        public DateTime At;
        public Dictionary<Guid, Customer> Value;
    }

    private static readonly ConcurrentDictionary<string, Slot> Cache = new ConcurrentDictionary<string, Slot>();
    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);

    public static Dictionary<Guid, Customer> Customers(AppDatabase db, Tenant tenant)
    {
        var key = tenant?.Id.ToString() ?? "";
        var slot = Cache.GetOrAdd(key, _ => new Slot());
        lock (slot.Gate)
        {
            if (slot.Value == null || DateTime.UtcNow - slot.At > Keep)
            {
                slot.Value = Load(db, tenant);
                slot.At = DateTime.UtcNow;
            }
            return slot.Value;
        }
    }

    public static Dictionary<Guid, Customer> Load(AppDatabase db, Tenant tenant)
    {
        var orderSet = (tenant == null ? db.SalesOrderSet : Scope.OfTenant(db, tenant, db.SalesOrderSet))
            .Where(o => o.Kind == OrderKind.ORDER && o.Deal.Company != null);
        var orders = orderSet.Select(o => new { o.Id, CompanyId = o.Deal.Company.Id, CompanyName = o.Deal.Company.Name, o.OrderDate, Deal = o.Deal }).ToList();
        var values = db.SalesOrderLineSet.Where(l => orderSet.Contains(l.SalesOrder))
            .Select(l => new { OrderId = l.SalesOrder.Id, l.Price, l.Count }).ToList()
            .GroupBy(l => l.OrderId).ToDictionary(g => g.Key, g => g.Sum(l => l.Price * l.Count));

        var result = new Dictionary<Guid, Customer>();
        foreach (var g in orders.GroupBy(o => o.CompanyId))
        {
            var c = new Customer { CompanyId = g.Key, Name = g.First().CompanyName ?? "" };
            foreach (var o in g)
                c.Orders.Add(new Order(o.OrderDate, values.TryGetValue(o.Id, out var v) ? v : 0m));
            c.FirstOrder = c.Orders.Min(o => o.Date.Date);
            c.LastOrder = c.Orders.Max(o => o.Date.Date);
            c.ValueBeforeStop = ValueBeforeStop(c.Orders);
            var lastDeal = g.OrderByDescending(o => o.OrderDate).First().Deal;
            c.Currency = ProductSettings.CurrencyCode(lastDeal?.Product) ?? "";
            result[c.CompanyId] = c;
        }

        var ids = result.Keys.ToList();
        var companies = db.CompanySet.Where(c => ids.Contains(c.Id)).ToList();
        var latestOwners = db.DealSet.Where(d => d.Company != null && ids.Contains(d.Company.Id) && d.Owner != null && d.DealStage != DealStage._0NONE && d.DealStage != DealStage._8MERGED)
            .Select(d => new { CompanyId = d.Company.Id, d.DateCreated, OwnerId = d.Owner.Id, OwnerName = d.Owner.Name }).ToList()
            .GroupBy(d => d.CompanyId).ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.DateCreated).First());
        foreach (var company in companies)
        {
            var c = result[company.Id];
            var salesperson = SalespersonOfTerritories(company);
            foreach (var t in company.Territories) c.Territories.Add(t.Id);
            if (salesperson != null)
            {
                c.SalespersonId = salesperson.Id;
                c.SalespersonName = salesperson.Name ?? "";
            }
            else if (latestOwners.TryGetValue(company.Id, out var owner))
            {
                c.SalespersonId = owner.OwnerId;
                c.SalespersonName = owner.OwnerName ?? "";
            }
        }
        return result;
    }

    private static AppUser SalespersonOfTerritories(Company company)
        => company.Territories.OrderBy(t => t.Name).SelectMany(t => t.Salespeople.OrderBy(u => u.Name)).FirstOrDefault();

    public static AppUser AssigneeOf(AppDatabase db, Company company)
    {
        var companyId = company.Id;
        var latestOwner = db.DealSet.Where(d => d.Company.Id == companyId && d.Owner != null && d.DealStage != DealStage._0NONE && d.DealStage != DealStage._8MERGED)
            .OrderByDescending(d => d.DateCreated).Select(d => d.Owner).FirstOrDefault();
        return TagRules.ChooseAssignee(false, null, null, SalespersonOfTerritories(company), latestOwner);
    }

    public static string RunDue(AppDatabase db)
    {
        var created = 0;
        var today = DateTime.Today;
        TenantRun.Each(db, "CustomerRetention", tenant => created += RunTenant(db, tenant, today), TimeSpan.FromMinutes(2));
        return created == 0 ? "" : created + " retention tasks";
    }

    public static int RunTenant(AppDatabase db, Tenant tenant, DateTime today)
    {
        if (!EnabledFor(db, tenant)) return 0;
        var created = 0;
        foreach (var customer in Load(db, tenant).Values)
        {
            try
            {
                var signal = Evaluate(customer.Orders, today);
                if (signal == null || !signal.Any) continue;
                var companyId = customer.CompanyId;
                var open = db.ActivitySet.Any(a => a.Company.Id == companyId && a.Source == ActivitySource.Retention
                    && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI));
                if (open) continue;
                var company = db.CompanySet.FirstOrDefault(c => c.Id == companyId);
                if (company == null) continue;
                if (CreateTask(db, tenant, company, signal)) created++;
            }
            catch (Exception ex)
            {
                App.Log.Error($"Retention: company '{customer.Name}' failed: {ex.Message}", ex);
            }
        }
        return created;
    }

    public static string Reasons(Signal s)
    {
        var parts = new List<string>();
        if (s.NotOrdering)
            parts.Add(Texts.Format(App.Translations.Retention.ReasonNotOrdering, (int)Math.Round(s.MedianGap), s.DaysSinceLast));

        if (s.Declining && !(s.NotOrdering && s.Recent <= 0m))
            parts.Add(Texts.Format(App.Translations.Retention.ReasonDeclining, s.Percent));
        return string.Join(", ", parts);
    }

    private static bool CreateTask(AppDatabase db, Tenant tenant, Company company, Signal signal)
    {
        var assignee = AssigneeOf(db, company);
        if (assignee == null)
        {
            App.Log.Warning($"Retention: company '{company.Name}': nobody to assign the task to (no salesperson of its territory, no deal owner), nothing created.");
            return false;
        }

        using var language = Texts.For(tenant ?? company.Tenant);
        var reasons = Reasons(signal);
        var task = new Activity
        {
            Type = ActivityType.Task,
            Source = ActivitySource.Retention,
            Name = Texts.Format(App.Translations.Retention.TaskName, company.Name ?? "", reasons),
            Description = "<p>" + WebUtility.HtmlEncode(Texts.Format(App.Translations.Retention.TaskDescription,
                (int)Math.Round(signal.MedianGap), signal.DaysSinceLast,
                signal.Recent.ToString("N0", CultureInfo.CurrentCulture), signal.YearBefore.ToString("N0", CultureInfo.CurrentCulture))) + "</p>",
            AssignedTo = assignee,
            PlannedTo = CallPlanner.PlanFor(assignee, DateTime.Now),
            Company = company,
            StepVisibility = StepVisibility.BUSINESS,
            DealStage = DealStage._0NONE,
            Tenant = tenant ?? company.Tenant,
        };
        task.ActivityState = ActivityState.NEW;
        db.ActivitySet.Add(task);

        db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"Retention: '{task.Name}' created for {assignee.Name}");
        return true;
    }

    public static Customer Of(AppDatabase db, IBusinessContext ctx, Guid companyId)
        => Customers(db, TenantContext.Current(db, ctx)).TryGetValue(companyId, out var c) ? c : new Customer();

    public static string ValueText(Customer c)
        => (c.ValueBeforeStop.ToString("N0", CultureInfo.CurrentCulture) + " " + (c.Currency ?? "")).Trim();

    public sealed class Changes
    {

        public List<Guid> Companies = new List<Guid>();
        public Dictionary<Guid, DateTime> GainedOn = new Dictionary<Guid, DateTime>();
        public Dictionary<Guid, DateTime> LostOn = new Dictionary<Guid, DateTime>();

        public List<Guid> Lost = new List<Guid>();

        public decimal LostValue;
        public string LostCurrency = "";
        public int GainedTotal => GainedOn.Count;
        public int LostTotal => LostOn.Count;
    }

    public static Changes ChangesIn(Dictionary<Guid, Customer> customers, DateTime from, DateTime to, ICollection<Guid> territoryIds, ICollection<Guid> companyIds, DateTime today)
    {
        var ch = new Changes();
        var at = new Dictionary<Guid, DateTime>();
        var currencies = new HashSet<string>();
        foreach (var c in (customers ?? new Dictionary<Guid, Customer>()).Values)
        {
            if (companyIds != null && companyIds.Count > 0 && !companyIds.Contains(c.CompanyId)) continue;
            if (territoryIds != null && territoryIds.Count > 0 && !c.Territories.Any(territoryIds.Contains)) continue;
            var gained = GainedIn(c.FirstOrder, from, to);
            var lost = LostIn(c.LastOrder, from, to, today);
            if (!gained && !lost) continue;
            if (gained) ch.GainedOn[c.CompanyId] = c.FirstOrder;
            if (lost)
            {
                ch.LostOn[c.CompanyId] = LostOn(c.LastOrder);
                ch.LostValue += c.ValueBeforeStop;
                currencies.Add(c.Currency ?? "");
            }
            at[c.CompanyId] = lost ? LostOn(c.LastOrder) : c.FirstOrder;
        }
        ch.Companies = at.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
        ch.Lost = ch.LostOn.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
        ch.LostCurrency = currencies.Count == 1 ? currencies.First() : "";
        return ch;
    }

    public static Changes ChangesOf(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territories, IEnumerable<Company> companies)
    {
        if (!Enabled(db, ctx)) return new Changes();
        var (start, end) = PartnerSales.Window(from, to);
        var tids = (territories ?? Enumerable.Empty<Territory>()).Where(x => x != null).Select(x => x.Id).ToHashSet();
        var cids = (companies ?? Enumerable.Empty<Company>()).Where(x => x != null).Select(x => x.Id).ToHashSet();
        return ChangesIn(Customers(db, TenantContext.Current(db, ctx)), start, end, tids, cids, DateTime.Today);
    }

    public static List<Company> LostCompanies(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territories, IEnumerable<Company> companies)
    {
        var ids = ChangesOf(db, ctx, from, to, territories, companies).Lost;
        if (ids.Count == 0) return new List<Company>();
        var rank = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        return Scope.Companies(db, ctx).Where(c => ids.Contains(c.Id)).ToList()
            .OrderBy(c => rank.TryGetValue(c.Id, out var n) ? n : int.MaxValue).ToList();
    }
}
