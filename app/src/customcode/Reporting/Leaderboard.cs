namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class Leaderboard
{
    public const int Shown = 10;

    public sealed class Sale
    {
        public string Partner = "";
        public string Salesperson = "";
        public long Units;
        public decimal Revenue;
        public string Currency = "";
    }

    public sealed class Row
    {
        public int Rank;
        public string Name = "";
        public long Units;
        public int Deals;

        public Dictionary<string, decimal> Revenue = new Dictionary<string, decimal>();

        public string RevenueText => string.Join(" + ", Revenue.OrderBy(x => x.Key)
            .Select(x => x.Value.ToString("N0", CultureInfo.CurrentCulture) + (x.Key == "" ? "" : " " + x.Key)));
    }

    public static List<Row> Rank(IEnumerable<Sale> sales, Func<Sale, string> key)
    {
        var rows = (sales ?? Enumerable.Empty<Sale>())
            .GroupBy(s => (key(s) ?? "").Trim())
            .Select(g =>
            {
                var row = new Row { Name = g.Key, Units = g.Sum(s => s.Units), Deals = g.Count() };
                foreach (var s in g)
                {
                    var c = (s.Currency ?? "").Trim();
                    row.Revenue[c] = (row.Revenue.TryGetValue(c, out var v) ? v : 0m) + s.Revenue;
                }
                return row;
            })
            .OrderByDescending(r => r.Units)
            .ThenByDescending(r => r.Revenue.Count == 0 ? 0m : r.Revenue.Values.Max())
            .ThenByDescending(r => r.Deals)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        for (var i = 0; i < rows.Count; i++)
            rows[i].Rank = i + 1;
        return rows;
    }
}
