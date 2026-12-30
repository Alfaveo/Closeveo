namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Reflection;

public static class DealLinks
{
    private static readonly PropertyInfo RelatedDealsProperty = typeof(Deal).GetProperty("RelatedDeals");
    private static bool missingLogged;

    internal static bool RelatedDealsAvailable => RelatedDealsProperty != null;

    private static ICollection<Deal> RelatedDealsOf(Deal deal)
    {
        if (deal == null)
            return null;
        if (RelatedDealsProperty == null)
        {
            if (!missingLogged)
            {
                missingLogged = true;
                App.Log.Warning("DealLinks: this build has no Deal.RelatedDeals - only the Created From Deal pair links deals.");
            }
            return null;
        }
        try
        {
            return RelatedDealsProperty.GetValue(deal) as ICollection<Deal>;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DealLinks: Related Deals of '{deal.Name}' could not be read: {ex.Message}");
            return null;
        }
    }

    internal static List<Deal> LinkedDealsOf(AppDatabase db, Deal deal, IQueryable<Deal> pool = null)
    {
        var result = new List<Deal>();
        if (db == null || deal == null)
            return result;

        var source = pool ?? Scope.OfTenant(db, deal.Tenant, db.DealSet);
        void Add(Deal d)
        {
            if (d != null && d.Id != deal.Id && result.All(x => x.Id != d.Id))
                result.Add(d);
        }

        foreach (var d in RelatedDealsOf(deal) ?? new List<Deal>())
            Add(d);
        if (RelatedDealsAvailable)
        {
            var id = deal.Id;
            foreach (var d in source.Where(d => d.RelatedDeals.Any(r => r.Id == id)).ToList())
                Add(d);
        }
        Add(deal.CreatedFromDeal);
        foreach (var d in source.Where(d => d.CreatedFromDeal == deal).ToList())
            Add(d);

        return result.OrderBy(d => d.DateCreated).ToList();
    }

    internal static bool Link(Deal a, Deal b)
    {
        if (a == null || b == null || a.Id == b.Id)
            return false;

        var changed = false;
        foreach (var (from, to) in new[] { (a, b), (b, a) })
        {
            var related = RelatedDealsOf(from);
            if (related == null || related.Any(x => x.Id == to.Id))
                continue;
            related.Add(to);
            changed = true;
        }

        if (changed)
            App.Log.Info($"DealLinks: '{a.Name}' and '{b.Name}' are now Related Deals of each other.");
        return changed;
    }
}
