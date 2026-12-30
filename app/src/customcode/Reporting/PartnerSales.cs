namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class PartnerSales
{

    public static (DateTime From, DateTime To) Window(DateTime? from, DateTime? to)
    {
        var end = (to ?? DateTime.Today).Date.AddDays(1).AddTicks(-1);
        var start = from?.Date ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(-11);
        return start > end ? (end.Date, start.Date.AddDays(1).AddTicks(-1)) : (start, end);
    }

    public static IQueryable<SalesOrder> Orders(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, OrderKind kind = null)
    {
        var (start, end) = Window(from, to);
        var k = kind ?? OrderKind.ORDER;
        var q = Scope.SalesOrders(db.SalesOrderSet, db, ctx).Where(o => o.Kind == k && o.OrderDate >= start && o.OrderDate <= end);
        var tids = Ids(territory);
        if (tids.Count > 0) q = q.Where(o => o.Territory != null && tids.Contains(o.Territory.Id));
        var pids = Ids(partner);
        if (pids.Count > 0) q = q.Where(o => o.Deal.Company != null && pids.Contains(o.Deal.Company.Id));
        return q;
    }

    public static List<SalesOrderLine> Lines(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
    {
        var ids = Orders(db, ctx, from, to, territory, partner).Select(o => o.Id).ToList();
        var lines = db.SalesOrderLineSet.Where(l => ids.Contains(l.SalesOrder.Id)).ToList();
        var iids = Ids(item);
        if (iids.Count > 0)
            lines = lines.Where(l => l.Product != null && iids.Contains(l.Product.Id)).ToList();
        return lines;
    }

    public static List<T> Of<T>(T one) where T : class => one == null ? new List<T>() : new List<T> { one };

    private static List<Guid> Ids(IEnumerable<Territory> items) => (items ?? Enumerable.Empty<Territory>()).Where(x => x != null).Select(x => x.Id).Distinct().ToList();
    private static List<Guid> Ids(IEnumerable<Company> items) => (items ?? Enumerable.Empty<Company>()).Where(x => x != null).Select(x => x.Id).Distinct().ToList();
    private static List<Guid> Ids(IEnumerable<Product> items) => (items ?? Enumerable.Empty<Product>()).Where(x => x != null).Select(x => x.Id).Distinct().ToList();

    public static decimal Revenue(SalesOrderLine line) => line.Price * line.Count;

    private static decimal Units(SalesOrderLine line) => SalesOrders.IsPhysical(line.Product) ? line.Count : 0m;

    private static string ItemName(SalesOrderLine line) => (line.Product?.Name ?? line.Name ?? "").Trim();

    private static int MonthKey(DateTime d) => d.Year * 100 + d.Month;

    public static IEnumerable<BarGraph.Label> MonthLabels(DateTime? from, DateTime? to)
    {
        var (start, end) = Window(from, to);
        var labels = new List<BarGraph.Label>();
        for (var m = new DateTime(start.Year, start.Month, 1); m <= end; m = m.AddMonths(1))
            labels.Add(new BarGraph.Label(m.ToString("MM/yy", CultureInfo.InvariantCulture), MonthKey(m)));
        return labels;
    }

    public static IEnumerable<BarGraph.Point> RevenueByMonth(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item)
            .GroupBy(l => MonthKey(l.SalesOrder.OrderDate))
            .Select(g => new BarGraph.Point(g.Key, g.Sum(Revenue)))
            .ToList();

    public static IEnumerable<BarGraph.Label> ItemLabels(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item)
            .GroupBy(ItemName)
            .OrderByDescending(g => g.Sum(Revenue))
            .Select(g => new BarGraph.Label(g.Key, g.Key))
            .ToList();

    public static IEnumerable<BarGraph.Point> UnitsByItem(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item)
            .GroupBy(ItemName)
            .Select(g => new BarGraph.Point(g.Key, (int)g.Sum(Units)))
            .ToList();

    public static IEnumerable<PieGraph.Slice> RevenueByTerritory(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item)
            .GroupBy(l => l.SalesOrder.Territory?.Name ?? App.Translations.PartnerSales.NoTerritory)
            .OrderByDescending(g => g.Sum(Revenue))
            .Select(g => new PieGraph.Slice(g.Key, g.Sum(Revenue)))
            .ToList();

    public static IEnumerable<PieGraph.Slice> ServiceByItem(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item = null)
        => ServiceOrders(db, ctx, from, to, territory, partner, item)
            .GroupBy(ServicedProductName)
            .OrderByDescending(g => g.Count())
            .Select(g => new PieGraph.Slice(g.Key, g.Count()))
            .ToList();

    public static List<SalesOrder> ServiceOrders(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
    {
        var orders = Orders(db, ctx, from, to, territory, partner, OrderKind.SERVICE).ToList();
        var iids = Ids(item);
        return iids.Count == 0 ? orders : orders.Where(o => ServicedProduct(o) != null && iids.Contains(ServicedProduct(o).Id)).ToList();
    }

    public static Product ServicedProduct(SalesOrder o) => o?.ServicedUnit?.Model?.Product ?? o?.ServicedUnit?.Model?.PriceTier?.Product;

    public static string ServicedProductName(SalesOrder o)
        => ServicedProduct(o)?.Name ?? o?.ServicedUnit?.ModelName ?? App.Translations.PartnerSales.NoUnit;

    public static decimal PartnerRevenue(AppDatabase db, IBusinessContext ctx, Company partner, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Product> item)
        => partner == null ? 0m : Lines(db, ctx, from, to, territory, Of(partner), item).Sum(Revenue);

    public static decimal PartnerUnits(AppDatabase db, IBusinessContext ctx, Company partner, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Product> item)
        => partner == null ? 0 : Lines(db, ctx, from, to, territory, Of(partner), item).Sum(Units);

    public static long PartnerOrders(AppDatabase db, IBusinessContext ctx, Company partner, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Product> item)
        => partner == null ? 0 : Lines(db, ctx, from, to, territory, Of(partner), item).Select(l => l.SalesOrder.Id).Distinct().Count();

    public static long PartnerServices(AppDatabase db, IBusinessContext ctx, Company partner, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Product> item)
        => partner == null ? 0 : ServiceOrders(db, ctx, from, to, territory, Of(partner), item).Count;

    public static string Summary(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
    {
        var lines = Lines(db, ctx, from, to, territory, partner, item);
        var orders = lines.Select(l => l.SalesOrder.Id).Distinct().Count();
        var units = lines.Sum(Units);
        var revenue = lines.Sum(Revenue);
        var currency = lines.Select(l => ProductSettings.EffectiveCurrency(l.SalesOrder.Deal?.Product)?.Code).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? "";
        var (start, end) = Window(from, to);
        return Texts.Format(App.Translations.PartnerSales.Summary, orders, units,
            revenue.ToString("N0", CultureInfo.GetCultureInfo("en-US")) + (currency == "" ? "" : " " + currency),
            start.ToString("d. M. yyyy"), end.ToString("d. M. yyyy"));
    }

    public static decimal TotalRevenue(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item).Sum(Revenue);

    public static decimal TotalUnits(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item).Sum(Units);

    public static decimal TotalOrders(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item).Select(l => l.SalesOrder.Id).Distinct().Count();

    public static decimal ServiceCount(AppDatabase db, IBusinessContext ctx, Company partner)
        => partner == null ? 0 : Orders(db, ctx, null, null, null, Of(partner), OrderKind.SERVICE).Count();

    public static decimal OfferCount(AppDatabase db, IBusinessContext ctx, Company partner)
    {
        if (partner == null) return 0;
        var offerType = StepRunner.FindTypeByName(db, "Offer");
        if (offerType == null) return 0;
        var (start, end) = Window(null, null);
        var pid = partner.Id;
        return Scope.Documents(db.GeneratedDocumentSet, db, ctx)
            .Count(d => d.Deal != null && d.Deal.Company != null && d.Deal.Company.Id == pid && d.DocumentType == offerType
                     && d.DocumentStatus != DocumentStatus.NEW && d.DocumentNumber != null && d.DocumentNumber != "" && d.DateCreated >= start && d.DateCreated <= end);
    }

    public static IQueryable<SalesOrder> Services(AppDatabase db, IBusinessContext ctx, Company partner)
    {
        var pid = partner?.Id ?? Guid.Empty;
        return Scope.SalesOrders(db.SalesOrderSet, db, ctx)
            .Where(o => o.Kind == OrderKind.SERVICE && o.Deal.Company != null && o.Deal.Company.Id == pid)
            .OrderByDescending(o => o.OrderDate);
    }

    public static decimal ActivePartners(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
        => Lines(db, ctx, from, to, territory, partner, item).Where(l => l.SalesOrder.Deal?.Company != null).Select(l => l.SalesOrder.Deal.Company.Id).Distinct().Count();

    public static List<Company> Ranked(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to, IEnumerable<Territory> territory, IEnumerable<Company> partner, IEnumerable<Product> item)
    {
        var ids = Lines(db, ctx, from, to, territory, partner, item)
            .Where(l => l.SalesOrder.Deal?.Company != null)
            .GroupBy(l => l.SalesOrder.Deal.Company.Id)
            .Where(g => g.Sum(Revenue) > 0m)
            .Select(g => g.Key)
            .ToList();
        return ids.Count == 0 ? new List<Company>() : Scope.Companies(db.CompanySet, db, ctx).Where(c => ids.Contains(c.Id)).ToList();
    }

    public static List<Company> Customers(AppDatabase db, IBusinessContext ctx, IEnumerable<Company> only)
    {
        var ids = Scope.SalesOrders(db.SalesOrderSet, db, ctx).Where(o => o.Deal.Company != null).Select(o => o.Deal.Company.Id).Distinct().ToList();
        var picked = Ids(only);
        if (picked.Count > 0) ids = ids.Where(picked.Contains).ToList();
        return Scope.Companies(db.CompanySet, db, ctx).Where(c => ids.Contains(c.Id)).ToList();
    }
}
