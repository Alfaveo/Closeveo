namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class StageNames
{

    public static string Of(AppDatabase db, Deal deal)
    {
        if (deal == null || deal.DealStage == null) return "";
        return For(deal.Product, deal.DealStage);
    }

    internal static string DefaultName(DealStage stage)
    {
        if (stage == null) return "";
        if (stage == DealStage._0NONE) return App.Translations.Deals.InquiryStage;
        return stage.Name ?? "";
    }

    public static string For(Product product, DealStage stage)
    {
        if (stage == null) return "";
        if (stage == DealStage._8MERGED) return DefaultName(stage);
        var chain = new List<string>();
        var seen = 0;
        for (var p = product; p != null && seen < 8; p = p.ParentProduct, seen++)
            chain.Add((p.StageNames ?? new List<ProcessStageName>()).Where(n => n.DealStage == stage).Select(n => n.Label).FirstOrDefault());
        return Pick(DefaultName(stage), chain);
    }

    public static bool Offered(Product product, DealStage from, DealStage to, bool byDefault)
    {
        var named = Named(product);
        if (named.Count == 0) return byDefault;
        if (!named.Contains(to)) return false;
        return byDefault || to == NextOwn(named, from);
    }

    public static DealStage ReopenTo(AppDatabase db, Deal deal)
    {
        var back = new[] { DealStage._5FOLLOWUP, DealStage._4SALES };
        if (db != null && deal != null)
        {
            var from = db.DealStageLogSet
                .Where(l => l.Deal == deal && l.ToStage == DealStage._7WON)
                .OrderByDescending(l => l.DateCreated)
                .Select(l => l.FromStage)
                .FirstOrDefault();
            if (from != null && back.Contains(from)) return from;
        }
        var named = Named(deal?.Product);
        return back.FirstOrDefault(s => named.Contains(s)) ?? DealStage._4SALES;
    }

    private static readonly DealStage[] Forward =
        { DealStage._1SCREENING, DealStage._2DEMO, DealStage._3TRIAL, DealStage._4SALES, DealStage._5FOLLOWUP, DealStage._6CONTRACT };

    public static DealStage NextOwn(IList<DealStage> named, DealStage from)
    {
        var i = Array.IndexOf(Forward, from);
        return Forward.Skip(i + 1).FirstOrDefault(s => named.Contains(s));
    }

    private static List<DealStage> Named(Product product)
    {
        var named = new List<DealStage>();
        var seen = 0;
        for (var p = product; p != null && seen < 8; p = p.ParentProduct, seen++)
            named.AddRange((p.StageNames ?? new List<ProcessStageName>()).Where(n => !string.IsNullOrWhiteSpace(n.Label)).Select(n => n.DealStage));
        return named;
    }

    public static string Pick(string defaultName, IEnumerable<string> chain)
    {
        foreach (var label in chain ?? Enumerable.Empty<string>())
            if (!string.IsNullOrWhiteSpace(label))
                return label.Trim();
        return defaultName ?? "";
    }

    public static string Column(AppDatabase db, IBusinessContext ctx, DealStage stage)
    {
        if (stage == null) return "";
        var labels = Scope.Products(db.ProductSet, db, ctx)
            .SelectMany(p => p.StageNames)
            .Where(n => n.DealStage == stage)
            .Select(n => n.Label)
            .ToList();
        var text = ColumnText(DefaultName(stage), labels);
        return stage == DealStage._0NONE ? text : text + " " + stage.Probability + "%";
    }

    public static string ColumnText(string defaultName, IEnumerable<string> labels)
    {
        var distinct = (labels ?? Enumerable.Empty<string>())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(l => l, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (distinct.Count == 0) return defaultName ?? "";
        var shown = string.Join(" / ", distinct.Take(3));
        return distinct.Count > 3 ? shown + " / …" : shown;
    }
}
