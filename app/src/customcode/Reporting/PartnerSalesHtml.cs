namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class PartnerSalesHtml
{
    private static string Times(decimal v) => ReportCharts.Number(v) + "×";

    private static string Units(decimal v) => v.ToString("#,##0.##", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

    public static string Render(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to,
        IEnumerable<Territory> territories, IEnumerable<Company> partners, IEnumerable<Product> items)
    {
        var lines = PartnerSales.Lines(db, ctx, from, to, territories, partners, items);
        var (start, end) = PartnerSales.Window(from, to);
        var t = App.Translations.PartnerSales;

        var months = ReportCharts.ByMonth(lines, l => l.SalesOrder.OrderDate, PartnerSales.Revenue, start, end);
        var byTerritory = lines.GroupBy(l => l.SalesOrder.Territory?.Name ?? t.NoTerritory)
            .Select(g => (g.Key, g.Sum(PartnerSales.Revenue))).OrderByDescending(x => x.Item2).ToList();
        var byItem = lines.GroupBy(l => (l.Product?.Name ?? l.Name ?? "").Trim())
            .Select(g => (g.Key, (decimal)g.Sum(l => SalesOrders.IsPhysical(l.Product) ? l.Count : 0)))
            .Where(x => x.Item2 > 0).OrderByDescending(x => x.Item2).ToList();
        var byPartner = lines.GroupBy(l => l.SalesOrder.Deal?.Company?.Name ?? "-")
            .Select(g => (g.Key, g.Sum(PartnerSales.Revenue))).OrderByDescending(x => x.Item2).ToList();
        var services = PartnerSales.ServiceOrders(db, ctx, from, to, territories, partners, items)
            .GroupBy(PartnerSales.ServicedProductName)
            .Select(g => (g.Key, (decimal)g.Count())).OrderByDescending(x => x.Item2).ToList();

        return ReportCharts.Grid(
            ReportCharts.Card(t.GraphRevenueByMonth, ReportCharts.Months(months)),
            ReportCharts.Card(t.GraphRevenueByTerritory, ReportCharts.Stacked(byTerritory)),
            ReportCharts.Card(t.GraphUnitsByProduct, ReportCharts.Bars(byItem, Units)),
            ReportCharts.Card(t.GraphRevenueByPartner, ReportCharts.Stacked(byPartner)),
            ReportCharts.Card(t.GraphServiceByProduct, ReportCharts.Stacked(services, Times)));
    }

    public static string Customers(AppDatabase db, IBusinessContext ctx, DateTime? from, DateTime? to,
        IEnumerable<Territory> territories, IEnumerable<Company> partners)
    {
        var (start, end) = PartnerSales.Window(from, to);
        var ch = Retention.ChangesOf(db, ctx, from, to, territories, partners);
        var g1 = ReportCharts.ByMonth(ch.GainedOn.Values, d => d, _ => 1m, start, end);
        var l1 = ReportCharts.ByMonth(ch.LostOn.Values, d => d, _ => 1m, start, end);
        var rows = g1.Select((x, i) => (x.Name, x.Value, l1[i].Value)).ToList();
        var r = App.Translations.Reports;
        return ReportCharts.Grid(ReportCharts.Card(r.GraphGainedLostByMonth, ReportCharts.Pairs(rows, r.Gained, r.LostCustomers)));
    }

    public static string Css() => ReportCharts.Css();
}
