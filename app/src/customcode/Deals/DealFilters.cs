namespace Closeveo;

using System;
using System.Linq;

public static class DealFilters
{

    public static IQueryable<Deal> ByItemModel(IQueryable<Deal> deals, string text)
    {
        var t = Normalize(text);
        if (t == "") return deals;
        return deals.Where(d => d.DealItems.Any(i => i.Name.ToLower().Contains(t)
            || (i.PriceItem != null && i.PriceItem.Name.ToLower().Contains(t))));
    }

    public static IQueryable<Deal> WithInquiries(IQueryable<Deal> deals, bool include)
        => include ? deals : deals.Where(d => d.DealStage != DealStage._0NONE);

    public static string Normalize(string text) => (text ?? "").Trim().ToLowerInvariant();
}
