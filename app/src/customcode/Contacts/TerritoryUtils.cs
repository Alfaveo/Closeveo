namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class TerritoryUtils
{

    public static string Subtitle(AppDatabase db, IBusinessContext ctx, Territory territory)
    {
        if (territory == null) return "";
        var territoryId = territory.Id;
        var companies = Scope.Companies(db.CompanySet, db, ctx).Count(c => c.Territories.Any(t => t.Id == territoryId));
        var deals = Scope.Deals(db.DealSet, db, ctx).Count(d => d.Territory == territory && d.DealStage != DealStage._0NONE && d.DealStage != DealStage._8MERGED);
        var people = (territory.Salespeople ?? new List<AppUser>()).Select(u => u.Name).Where(n => !string.IsNullOrWhiteSpace(n)).OrderBy(n => n).ToList();
        return SubtitleText(companies, deals, people);
    }

    public static string SubtitleText(int companies, int deals, IReadOnlyList<string> people)
    {
        var parts = new List<string>
        {
            Texts.Format(App.Translations.Territory.CompaniesCount, companies),
            Texts.Format(App.Translations.Territory.DealsCount, deals),
        };
        parts.Add(people == null || people.Count == 0 ? App.Translations.Territory.NobodyCovers : string.Join(", ", people));
        return string.Join(" · ", parts);
    }

    public static T DefaultFor<T>(T own, T companys) where T : class => own ?? companys;

    public static bool FillFromCompany(Deal deal)
    {
        if (deal == null || deal.Territory != null || deal.Company?.Territories == null) return false;
        var only = deal.Company.Territories.Count == 1 ? deal.Company.Territories.First() : null;
        if (only == null) return false;
        deal.Territory = DefaultFor(deal.Territory, only);
        return true;
    }

    public static IQueryable<Territory> Mine(AppDatabase db, IBusinessContext ctx)
    {
        var me = TenantContext.AppUserOf(db, ctx);
        if (me == null) return Scope.Territories(db.TerritorySet, db, ctx).Where(x => false);
        return Scope.Territories(db.TerritorySet, db, ctx).Where(t => t.Salespeople.Any(u => u == me));
    }
}
