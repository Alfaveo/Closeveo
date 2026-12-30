namespace Closeveo;

public static class ImpactMetrics
{
    public const int MaxWindows = 6;

    public const int MinDaysToCompare = 14;

    public sealed class Window
    {
        public int Version;
        public string Source = "";
        public DateTime From, To;
        public int DealsCreated, Won, Lost, Calls, Assessed;
        public Dictionary<string, int> LossReasons = new Dictionary<string, int>();
        public Dictionary<string, int> Verdicts = new Dictionary<string, int>();
        public decimal AiCost;
        public double Days => (To - From).TotalDays;
        public decimal? WinRate => Won + Lost == 0 ? (decimal?)null : Math.Round(100m * Won / (Won + Lost), 0);
    }

    public sealed class Model
    {
        public string Family = "";
        public List<Window> Windows = new List<Window>();
        public int OpenNew, OpenAi;
    }

    public static Model Compute(AppDatabase db, Product product, DateTime? now = null)
    {
        var root = ConfigurationVersions.RootOf(product);
        var m = new Model { Family = root?.Name ?? "" };
        if (root == null) return m;
        var end = now ?? DateTime.Now;

        var family = ConfigurationVersions.Family(db, root).Select(p => p.Id).ToHashSet();
        var versions = db.ConfigurationVersionSet.Where(v => v.Product == root).OrderByDescending(v => v.Number).Take(MaxWindows).ToList();
        versions.Reverse();
        if (versions.Count == 0) return m;
        var from = versions[0].DateCreated;

        var familyIds = family.ToList();
        var deals = db.DealSet.Where(d => d.Product != null && familyIds.Contains(d.Product.Id) && d.QualifiedAt != null && d.DealStage != DealStage._8MERGED)
            .Select(d => new { d.Id, d.QualifiedAt, d.ReasonForLossOrWin })
            .ToList();
        var log = db.DealStageLogSet
            .Where(l => l.DateCreated >= from && l.Deal != null && l.Deal.QualifiedAt != null && l.Deal.DealStage != DealStage._8MERGED && l.Deal.Product != null && familyIds.Contains(l.Deal.Product.Id))
            .Select(l => new { DealId = l.Deal.Id, l.DateCreated, Won = l.ToStage == DealStage._7WON, Lost = l.ToStage == DealStage._9LOST && l.FromStage != DealStage._0NONE })
            .ToList();
        var calls = db.ActivitySet
            .Where(a => (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting) && a.ActivityState != ActivityState.CANCEL
                        && a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI && a.DateCreated >= from
                        && a.Deal != null && a.Deal.Product != null && familyIds.Contains(a.Deal.Product.Id))
            .Select(a => new { a.Id, a.DateCreated })
            .ToList();
        var callIds = calls.Select(c => c.Id).ToHashSet();
        var verdicts = db.ActivityMetricSet
            .Where(x => x.Code == AssessmentMetrics.VerdictCode && x.Activity != null && x.Activity.DateCreated >= from)
            .Select(x => new { ActivityId = x.Activity.Id, x.CapturedAt, x.Value })
            .ToList()
            .Where(x => callIds.Contains(x.ActivityId))
            .GroupBy(x => x.ActivityId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CapturedAt ?? DateTime.MinValue).First().Value);
        var usage = db.AiUsageSet
            .Where(u => u.DateCreated >= from
                        && ((u.Product != null && familyIds.Contains(u.Product.Id))
                            || (u.Deal != null && u.Deal.Product != null && familyIds.Contains(u.Deal.Product.Id))))
            .Select(u => new { u.DateCreated, u.CostUsd })
            .ToList();

        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            var w = new Window { Version = (int)v.Number, Source = v.Source ?? "", From = v.DateCreated, To = i + 1 < versions.Count ? versions[i + 1].DateCreated : end };
            bool In(DateTime at) => at >= w.From && at < w.To;
            w.DealsCreated = deals.Count(d => d.QualifiedAt.HasValue && In(d.QualifiedAt.Value));
            var won = log.Where(l => l.Won && In(l.DateCreated)).Select(l => l.DealId).Distinct().ToList();
            var lost = log.Where(l => l.Lost && In(l.DateCreated)).Select(l => l.DealId).Distinct().ToList();
            w.Won = won.Count;
            w.Lost = lost.Count;
            foreach (var id in lost)
            {
                var cat = SalesResults.LossCategory(deals.First(d => d.Id == id).ReasonForLossOrWin);
                w.LossReasons[cat] = w.LossReasons.TryGetValue(cat, out var n) ? n + 1 : 1;
            }
            var inWindow = calls.Where(c => In(c.DateCreated)).ToList();
            w.Calls = inWindow.Count;
            foreach (var c in inWindow)
            {
                if (!verdicts.TryGetValue(c.Id, out var value)) continue;
                w.Assessed++;
                var key = AssessmentMetrics.IsContractVerdict(value) ? value : AssessmentMetrics.NoContractVerdict;
                w.Verdicts[key] = w.Verdicts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
            w.AiCost = usage.Where(u => In(u.DateCreated)).Sum(u => u.CostUsd);
            m.Windows.Add(w);
        }

        var open = db.ActivitySet.Where(a => a.DefaultActivity != null && a.DefaultActivity.Product != null
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .Select(a => new { Product = a.DefaultActivity.Product.Id, Ai = a.ActivityState == ActivityState.AI }).ToList()
            .Where(x => family.Contains(x.Product)).ToList();
        m.OpenAi = open.Count(x => x.Ai);
        m.OpenNew = open.Count - m.OpenAi;
        return m;
    }

    public static string Text(Model m)
    {
        var sb = new StringBuilder("## Impact of the configuration versions\n");
        if (m.Windows.Count == 0)
            return sb.Append("(no configuration version yet - nothing to compare)\n").ToString();
        foreach (var w in m.Windows)
        {
            sb.Append($"- v{w.Version} ({w.Source.ToLowerInvariant()}), {w.From:yyyy-MM-dd} to {w.To:yyyy-MM-dd}, {w.Days:0} days")
              .Append(w.Days < MinDaysToCompare ? " - too young to compare" : "").Append(": ")
              .Append($"{w.DealsCreated} new deals, {w.Won} won, {w.Lost} lost")
              .Append(w.WinRate.HasValue ? $" (win rate {w.WinRate}%)" : "")
              .Append($", {w.Calls} calls, {w.Assessed} assessed");
            if (w.LossReasons.Count > 0) sb.Append("; losses: ").Append(string.Join(", ", w.LossReasons.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")));
            if (w.Verdicts.Count > 0) sb.Append("; verdicts: ").Append(string.Join(", ", w.Verdicts.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")));
            sb.Append($"; AI cost {w.AiCost:0.00} USD\n");
        }
        sb.Append($"Open work now: {m.OpenNew} activities in NEW, {m.OpenAi} being prepared by the AI.\n");
        return sb.ToString();
    }

    public static string Html(AppDatabase db, Product product)
    {
        Model m;
        try { m = Compute(db, product); }
        catch (Exception ex) { return "<p style=\"color:#c62828\">" + FactSheet.Enc(Texts.Format(App.Translations.Versions.ImpactFailed, ex.Message)) + "</p>"; }
        if (m.Windows.Count == 0)
            return "<p>" + Texts.Format(FactSheet.Enc(App.Translations.Versions.ImpactNoVersion), $"<strong>{FactSheet.Enc(m.Family)}</strong>") + "</p>";
        var sb = new StringBuilder();
        sb.Append("<p>").Append(Texts.Format(FactSheet.Enc(App.Translations.Versions.ImpactIntro), $"<strong>{FactSheet.Enc(m.Family)}</strong>")).Append(" ")
          .Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.ImpactYoung, MinDaysToCompare))).Append("</p>");
        sb.Append("<table class=\"impact\" style=\"border-collapse:collapse;width:100%\"><tr style=\"text-align:left;border-bottom:1px solid #ccc\">")
          .Append(string.Concat(new[] { App.Translations.Versions.ColVersion, App.Translations.Versions.ColFrom, App.Translations.Versions.ColDays, App.Translations.Versions.ColNewDeals, App.Translations.Versions.ColWon, App.Translations.Versions.ColLost, App.Translations.Versions.ColWinRate, App.Translations.Versions.ColCalls, App.Translations.Versions.ColAssessed, App.Translations.Versions.ColVerdicts, App.Translations.Versions.ColLossReasons, App.Translations.Versions.ColAiCost }.Select(h => "<th>" + FactSheet.Enc(h) + "</th>"))).Append("</tr>");
        foreach (var w in m.Windows)
        {
            var young = w.Days < MinDaysToCompare;
            sb.Append("<tr style=\"border-bottom:1px solid #eee").Append(young ? ";color:#888" : "").Append("\">")
              .Append($"<td>v{w.Version} <small>{FactSheet.Enc(ConfigurationVersions.SourceLabel(w.Source))}</small></td>")
              .Append($"<td>{w.From:d. M. yyyy}</td><td>{w.Days:0}</td><td>{w.DealsCreated}</td><td>{w.Won}</td><td>{w.Lost}</td>")
              .Append($"<td>{(w.WinRate.HasValue ? w.WinRate + " %" : "-")}</td><td>{w.Calls}</td><td>{w.Assessed}</td>")
              .Append("<td>").Append(FactSheet.Enc(string.Join(", ", w.Verdicts.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")))).Append("</td>")
              .Append("<td>").Append(FactSheet.Enc(string.Join(", ", w.LossReasons.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")))).Append("</td>")
              .Append($"<td>{w.AiCost:0.00} USD</td></tr>");
        }
        sb.Append("</table>");
        var compared = m.Windows.Where(w => w.Days >= MinDaysToCompare).ToList();
        if (compared.Count >= 2)
        {
            var a = compared[compared.Count - 2];
            var b = compared[compared.Count - 1];
            sb.Append("<p>").Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.Against, b.Version, a.Version)) + " ")
              .Append(a.WinRate.HasValue && b.WinRate.HasValue ? FactSheet.Enc(Texts.Format(App.Translations.Versions.WinRateChange, a.WinRate, b.WinRate)) + " " : "")
              .Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.NewDealsChange, Per30(a.DealsCreated, a.Days).ToString("0.#"), Per30(b.DealsCreated, b.Days).ToString("0.#")))).Append("</p>");
        }
        sb.Append("<p>").Append(Texts.Format(FactSheet.Enc(App.Translations.Versions.OpenWork), $"<strong>{m.OpenNew}</strong>", $"<strong>{m.OpenAi}</strong>")).Append("</p>");
        return sb.ToString();
    }

    public static CommandResult StartReview(AppDatabase db, Product product)
    {
        var root = ConfigurationVersions.RootOf(product);
        if (root == null) return new CommandResult(false, App.Translations.Analysis.Product);
        var open = db.ProcessAnalysisSet.Where(a => a.Kind == AnalysisRules.KindReview).ToList()
            .FirstOrDefault(a => ConfigurationVersions.RootOf(a.Product)?.Id == root.Id && AnalysisRules.IsOpen(a));
        if (open != null)
            return new CommandResult(false, Texts.Format(App.Translations.Analysis.ReviewStillOpenFinishCancel, open.Name));
        var analysis = db.ProcessAnalysisSet.Add(new ProcessAnalysis
        {
            Name = $"{root.Name} - review {DateTime.Now:yyyy-MM-dd}",
            Kind = AnalysisRules.KindReview,
            Status = AnalysisStatus.DRAFT,
            Product = root,
            Notes = "",
            SourceUrls = "",
            Brief = "",
            Error = "",
        });
        db.SaveChanges();
        return new CommandResult(true, Texts.Format(App.Translations.Analysis.ReviewCreatedOpenAnalysesTab, analysis.Name));
    }

    private static double Per30(int count, double days) => days <= 0 ? 0 : count * 30.0 / days;
}
