namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class SalesResults
{

    public static string NoCategory => App.Translations.Kpi.NoLossCategory;
    public const string NoVerdict = "(no verdict)";
    public const int DefaultWindowDays = 30;

    public sealed class Figures
    {
        public string Label = "";

        public int DealsLost;
        public Dictionary<string, int> LossReasons = new Dictionary<string, int>();

        public int Recordings;
        public int RecordingsMatched;
        public int RecordingsAutoInquiry;
        public int RecordingsUnmatched;
        public decimal RecordingMatchShare;

        public int CallsFinished;
        public int CallsWithEvidence;
        public int CallsAssessed;
        public decimal AssessmentCoverage;

        public int DealsOnLadder;
        public int DealsWithStageLog;
        public decimal StageLogCompleteness;
        public int StageMoves;

        public int Assessments;
        public int AssessmentsWithoutMetric;
        public Dictionary<string, int> Verdicts = new Dictionary<string, int>();
    }

    public sealed class Model
    {
        public DateTime From, To;
        public string ProductLabel = "", OwnerLabel = "";
        public Figures Total = new Figures { Label = "total" };
        public List<Figures> ByProduct = new List<Figures>();
        public List<Figures> ByOwner = new List<Figures>();
        public DateTime? StageLogEarliest;
        public string TerritoryLabel = "";

        public List<Leaderboard.Row> TopPartners = new List<Leaderboard.Row>();
        public List<Leaderboard.Row> TopSalespeople = new List<Leaderboard.Row>();
    }

    public static (DateTime From, DateTime To) DefaultWindow(DateTime now) => (now.AddDays(-DefaultWindowDays), now);

    internal sealed class Preloaded
    {
        public List<Deal> Deals;
        public List<(Guid DealId, DealStage FromStage, DealStage ToStage, DateTime At)> Log;
        public IEnumerable<KpiUtils.Act> Activities;
        public Dictionary<Guid, KpiUtils.CallFlag> CallFlags;
    }

    public static Model Compute(AppDatabase db, Product product, AppUser owner, DateTime? from, DateTime? to, Tenant tenant = null, Territory territory = null)
        => Compute(db, product, owner, from, to, tenant, territory, null);

    internal static Model Compute(AppDatabase db, Product product, AppUser owner, DateTime? from, DateTime? to, Tenant tenant, Territory territory, Preloaded pre)
    {
        var now = DateTime.Now;
        var window = from.HasValue && to.HasValue && to.Value > from.Value ? (from.Value, to.Value) : DefaultWindow(now);
        var m = new Model { From = window.Item1, To = window.Item2, ProductLabel = product?.Name ?? "", OwnerLabel = owner?.Name ?? "" };
        m.TerritoryLabel = territory?.Name ?? "";
        var fromAt = m.From;
        var toAt = m.To;

        List<Deal> deals;
        HashSet<Guid> dealIds;
        List<LogRow> log;
        List<KpiUtils.Act> calls;
        Dictionary<Guid, KpiUtils.CallFlag> flags;
        if (pre != null)
        {
            deals = pre.Deals.Where(d => d.QualifiedAt != null && d.DealStage != DealStage._8MERGED).ToList();
            dealIds = new HashSet<Guid>(deals.Select(d => d.Id));
            log = pre.Log.Where(l => dealIds.Contains(l.DealId))
                .Select(l => new LogRow { DealId = l.DealId, FromStage = l.FromStage, ToStage = l.ToStage, At = l.At }).ToList();
            var unscoped = product == null && owner == null && territory == null;
            calls = pre.Activities
                .Where(a => a.IsCall && a.DateCreated >= fromAt && a.DateCreated <= toAt)
                .Where(a => a.DealId == null || a.IsOnRecordingInquiry ? unscoped : dealIds.Contains(a.DealId.Value))
                .ToList();
            flags = pre.CallFlags ?? new Dictionary<Guid, KpiUtils.CallFlag>();
        }
        else
        {
            var products = db.ProductSet.ToList();
            var familyIds = product == null ? null : FamilyIds(product, products);
            var allTenants = tenant == null;
            IQueryable<Deal> dealQuery = db.DealSet.Where(d => d.QualifiedAt != null && d.DealStage != DealStage._8MERGED)
                .Include(d => d.Tenant).Include(d => d.Product).Include(d => d.Owner)
                .Include(d => d.Territory).Include(d => d.Company);
            if (!allTenants)
                dealQuery = dealQuery.Where(d => d.Tenant == tenant);
            deals = dealQuery.ToList()
                .Where(d => KpiUtils.InTenant(tenant, d.Tenant))
                .Where(d => familyIds == null || (d.Product != null && familyIds.Contains(d.Product.Id)))
                .Where(d => owner == null || (d.Owner != null && d.Owner.Id == owner.Id))
                .Where(d => territory == null || (d.Territory != null && d.Territory.Id == territory.Id))
                .ToList();
            dealIds = new HashSet<Guid>(deals.Select(d => d.Id));

            IQueryable<DealStageLog> logQuery = db.DealStageLogSet.Include(l => l.Deal);
            if (!allTenants)
                logQuery = logQuery.Where(l => l.Deal != null && l.Deal.Tenant == tenant);
            log = new List<LogRow>();
            foreach (var l in logQuery.ToList())
            {
                var deal = l.Deal;
                if (deal != null && dealIds.Contains(deal.Id))
                    log.Add(new LogRow { DealId = deal.Id, FromStage = l.FromStage, ToStage = l.ToStage, At = l.DateCreated });
            }

            var callQuery = db.ActivitySet
                .Where(a => (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
                            && a.ActivityState != ActivityState.CANCEL
                            && a.DateCreated >= fromAt && a.DateCreated <= toAt);
            calls = KpiUtils.Acts(callQuery)
                .Where(a => a.DealId == null || a.IsOnRecordingInquiry
                    ? (product == null && owner == null && territory == null
                       && KpiUtils.InTenantId(tenant, a.TenantId))
                    : dealIds.Contains(a.DealId.Value))
                .ToList();
            flags = KpiUtils.CallFlags(db, callQuery);
        }
        var callIds = new HashSet<Guid>(calls.Select(c => c.Id));
        Dictionary<Guid, ActivityMetric> metrics;
        Dictionary<Guid, string> outputs;
        if (db == null)
        {
            m.StageLogEarliest = log.OrderBy(l => l.At).Select(l => (DateTime?)l.At).FirstOrDefault();
            metrics = new Dictionary<Guid, ActivityMetric>();
            outputs = new Dictionary<Guid, string>();
        }
        else
        {
            m.StageLogEarliest = db.DealStageLogSet.OrderBy(l => l.DateCreated).Select(l => (DateTime?)l.DateCreated).FirstOrDefault();
            metrics = db.ActivityMetricSet
                .Where(x => x.Code == AssessmentMetrics.VerdictCode && x.Activity != null
                            && x.Activity.DateCreated >= fromAt && x.Activity.DateCreated <= toAt)
                .Include(x => x.Activity)
                .ToList()
                .Where(x => callIds.Contains(x.Activity.Id))
                .GroupBy(x => x.Activity.Id)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CapturedAt ?? DateTime.MinValue).First());

            outputs = db.ActivitySet
                .Where(a => a.PreviousActivity != null
                            && a.PreviousActivity.DateCreated >= fromAt && a.PreviousActivity.DateCreated <= toAt
                            && a.ActivityState != ActivityState.CANCEL
                            && a.DefaultActivity != null && a.DefaultActivity.StepOperation == StepOperation.AI_ASSESSMENT)
                .OrderBy(a => a.DateCreated)
                .Select(a => new { CallId = a.PreviousActivity.Id, Output = a.ActivitySummary })
                .ToList()
                .Where(x => callIds.Contains(x.CallId))
                .GroupBy(x => x.CallId)
                .ToDictionary(g => g.Key, g => g.First().Output);
        }

        var evidence = new Dictionary<Guid, bool>();
        var recording = new Dictionary<Guid, bool>();
        var assessment = new Dictionary<Guid, string>();

        var missing = calls.Where(c => !flags.ContainsKey(c.Id)).Select(c => c.Id).ToList();
        if (db != null && missing.Count > 0)
        {
            flags = new Dictionary<Guid, KpiUtils.CallFlag>(flags);
            foreach (var kv in KpiUtils.CallFlags(db, db.ActivitySet.Where(a => missing.Contains(a.Id))))
                flags[kv.Key] = kv.Value;
        }
        foreach (var c in calls)
        {
            flags.TryGetValue(c.Id, out var flag);
            evidence[c.Id] = flag.Evidence;
            recording[c.Id] = flag.Recording;
            assessment[c.Id] = outputs.TryGetValue(c.Id, out var output) && !string.IsNullOrWhiteSpace(output) ? output : null;
        }

        var stagesByDeal = log.GroupBy(l => l.DealId).ToDictionary(g => g.Key, g => g.Select(l => l.ToStage).ToList());
        var ctx = new Context { Deals = deals, Log = log, StagesByDeal = stagesByDeal, Calls = calls, Evidence = evidence, Recording = recording, Assessment = assessment, Metrics = metrics, From = m.From, To = m.To };

        m.Total = Fill("total", ctx, deals, calls);
        m.Total.Label = "total";

        var callsByDeal = calls.Where(c => c.DealId.HasValue).ToLookup(c => c.DealId.Value);
        foreach (var g in deals.Where(d => d.Product != null).GroupBy(d => d.Product.Id).OrderBy(g => g.First().Product.Name))
            m.ByProduct.Add(Fill(g.First().Product.Name, ctx, g.ToList(), g.SelectMany(d => callsByDeal[d.Id]).ToList()));
        foreach (var g in deals.Where(d => d.Owner != null).GroupBy(d => d.Owner.Id).OrderBy(g => g.First().Owner.Name))
            m.ByOwner.Add(Fill(g.First().Owner.Name, ctx, g.ToList(), g.SelectMany(d => callsByDeal[d.Id]).ToList()));

        var wonAt = log.Where(l => l.ToStage == DealStage._7WON).GroupBy(l => l.DealId).ToDictionary(g => g.Key, g => g.Max(l => l.At));
        var won = deals.Where(d => d.DealStage == DealStage._7WON)
            .Where(d =>
            {
                var at = wonAt.TryGetValue(d.Id, out var w) ? w : (d.ChangedAt ?? d.DateCreated);
                return at >= m.From && at <= m.To;
            })
            .Select(d => new Leaderboard.Sale
            {
                Partner = d.Company?.Name ?? "",
                Salesperson = d.Owner?.Name ?? "",
                Units = (d.DealItems ?? new List<DealItem>()).Where(i => !i.Optional).Sum(i => i.Count),
                Revenue = d.Value,
                Currency = ProductSettings.EffectiveCurrency(d.Product)?.Code ?? "",
            })
            .ToList();
        m.TopPartners = Leaderboard.Rank(won, s => s.Partner);
        m.TopSalespeople = Leaderboard.Rank(won, s => s.Salesperson);
        return m;
    }

    private sealed class LogRow
    {
        public Guid DealId;
        public DealStage FromStage;
        public DealStage ToStage;
        public DateTime At;
    }

    private sealed class Context
    {
        public List<Deal> Deals;
        public List<LogRow> Log;
        public Dictionary<Guid, List<DealStage>> StagesByDeal;
        public List<KpiUtils.Act> Calls;
        public Dictionary<Guid, bool> Evidence, Recording;
        public Dictionary<Guid, string> Assessment;
        public Dictionary<Guid, ActivityMetric> Metrics;
        public DateTime From, To;
    }

    private static Figures Fill(string label, Context ctx, List<Deal> deals, List<KpiUtils.Act> calls)
    {
        var f = new Figures { Label = label };
        var ids = new HashSet<Guid>(deals.Select(d => d.Id));
        var byId = deals.ToDictionary(d => d.Id);

        var lostIds = ctx.Log
            .Where(l => ids.Contains(l.DealId) && KpiUtils.IsDealLoss(l.FromStage, l.ToStage) && l.At >= ctx.From && l.At <= ctx.To)
            .Select(l => l.DealId).Distinct().ToList();
        f.DealsLost = lostIds.Count;
        foreach (var id in lostIds)
        {
            var cat = DealLossGate.CategoryOf(byId[id]);
            f.LossReasons[cat] = f.LossReasons.TryGetValue(cat, out var n) ? n + 1 : 1;
        }

        foreach (var c in calls.Where(c => ctx.Recording[c.Id]))
        {
            f.Recordings++;
            if (c.IsOnRecordingInquiry) f.RecordingsAutoInquiry++;
            else if (c.DealId.HasValue || c.ContactId.HasValue) f.RecordingsMatched++;
            else f.RecordingsUnmatched++;
        }
        f.RecordingMatchShare = Share(f.RecordingsMatched, f.Recordings);

        var finished = calls.Where(c => c.ActivityState != ActivityState.NEW && c.ActivityState != ActivityState.AI).ToList();
        f.CallsFinished = finished.Count;
        var withEvidence = finished.Where(c => ctx.Evidence[c.Id]).ToList();
        f.CallsWithEvidence = withEvidence.Count;
        f.CallsAssessed = withEvidence.Count(c => ctx.Assessment[c.Id] != null);
        f.AssessmentCoverage = Share(f.CallsAssessed, f.CallsWithEvidence);

        var ladder = deals.Where(d => d.DealStage != null && d.DealStage != DealStage._0NONE && d.DealStage != DealStage._1SCREENING && d.DealStage != DealStage._8MERGED).ToList();
        f.DealsOnLadder = ladder.Count;
        f.DealsWithStageLog = ladder.Count(d => ctx.StagesByDeal.TryGetValue(d.Id, out var stages) && stages.Any(s => s == d.DealStage));
        f.StageLogCompleteness = Share(f.DealsWithStageLog, f.DealsOnLadder);
        f.StageMoves = ctx.Log.Count(l => ids.Contains(l.DealId) && l.FromStage != DealStage._0NONE && l.ToStage != DealStage._8MERGED && l.At >= ctx.From && l.At <= ctx.To);

        foreach (var c in calls.Where(c => ctx.Assessment[c.Id] != null))
        {
            f.Assessments++;
            if (!ctx.Metrics.TryGetValue(c.Id, out var metric))
            {
                f.AssessmentsWithoutMetric++;
                continue;
            }
            var v = string.IsNullOrWhiteSpace(metric.Value) ? NoVerdict : metric.Value;
            f.Verdicts[v] = f.Verdicts.TryGetValue(v, out var n) ? n + 1 : 1;
        }
        return f;
    }

    public static string LossCategory(string reason)
    {
        var text = DealExportUtils.PlainText(reason ?? "") ?? "";
        var m = Regex.Match(text, @"\[([A-Za-zÁ-ž_ -]{2,40})\]");
        if (!m.Success)
            return NoCategory;
        var cat = m.Groups[1].Value.Trim().ToUpperInvariant();
        return cat == "NEURCENO" || cat == "NEURČENO" ? NoCategory : cat;
    }

    private static HashSet<Guid> FamilyIds(Product product, List<Product> all)
    {
        var ids = new HashSet<Guid> { product.Id };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var p in all)
                if (p.ParentProduct != null && ids.Contains(p.ParentProduct.Id) && ids.Add(p.Id))
                    changed = true;
        }
        return ids;
    }

    private static decimal Share(int part, int whole) => whole == 0 ? 0m : Math.Round(100m * part / whole, 1);

    public static string ToJson(Model m) => System.Text.Json.JsonSerializer.Serialize(new
    {
        from = m.From,
        to = m.To,
        product = m.ProductLabel,
        owner = m.OwnerLabel,
        total = Row(m.Total),
        byProduct = m.ByProduct.Select(Row).ToList(),
        byOwner = m.ByOwner.Select(Row).ToList(),
    });

    private static object Row(Figures f) => new
    {
        f.Label,
        f.DealsLost,
        f.LossReasons,
        f.Recordings,
        f.RecordingsMatched,
        f.RecordingsAutoInquiry,
        f.RecordingsUnmatched,
        f.RecordingMatchShare,
        f.CallsFinished,
        f.CallsWithEvidence,
        f.CallsAssessed,
        f.AssessmentCoverage,
        f.DealsOnLadder,
        f.DealsWithStageLog,
        f.StageLogCompleteness,
        f.StageMoves,
        f.Assessments,
        f.AssessmentsWithoutMetric,
        f.Verdicts,
    };
}

public static class AssessmentMetrics
{
    public const string VerdictCode = "assessment_verdict";
    public const string Source = "AI_ASSESSMENT";

    public static readonly string[] VerdictTokens = { "CONTINUE", "CONDITIONAL", "VERIFY", "STOP" };
    public const string NoContractVerdict = "(no machine verdict)";

    private static readonly Regex ContractVerdict = new Regex(@"\[\s*VERDI(?:CT|KT)\s*:\s*([A-Za-z_]{2,20})\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsContractVerdict(string value) => value != null && Array.IndexOf(VerdictTokens, value) >= 0;

    public static string VerdictOf(string assessmentHtml)
    {
        var text = DealExportUtils.PlainText(assessmentHtml ?? "") ?? "";
        var contract = ContractVerdict.Match(text);
        if (contract.Success && IsContractVerdict(contract.Groups[1].Value.ToUpperInvariant()))
            return contract.Groups[1].Value.ToUpperInvariant();

        var m = Regex.Match(text, @"\[([A-Za-zÁ-ž_ -]{2,40})\]");
        if (m.Success)
            return m.Groups[1].Value.Trim().ToUpperInvariant();
        m = Regex.Match(text, @"(?:Verdict|Verdikt|Hodnocen[ií])\s*[:\-]\s*([A-Za-zÁ-ž]{2,40})", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim().ToUpperInvariant() : SalesResults.NoVerdict;
    }

    public static bool Record(AppDatabase db, Activity call)
    {
        if (db == null || call == null)
            return false;
        var output = ActivityEvidence.AssessmentOf(db, call);
        if (output == null)
            return false;
        var verdict = VerdictOf(output);
        var row = db.ActivityMetricSet.Where(x => x.Activity == call && x.Code == VerdictCode).ToList().FirstOrDefault();
        if (row != null && row.Value == verdict)
            return false;
        if (row == null)
            row = db.ActivityMetricSet.Add(new ActivityMetric { Activity = call, Code = VerdictCode, Source = Source, Name = $"Assessment verdict: {call.Name}" });
        row.Value = verdict;
        row.ValueNumber = 0;
        row.CapturedAt = DateTime.Now;
        return true;
    }

    public static int Backfill(AppDatabase db, int days = 400)
    {
        var since = DateTime.Now.AddDays(-days);
        var callIds = db.ActivitySet
            .Where(a => (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
                        && a.ActivityState != ActivityState.CANCEL && a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI
                        && a.DateCreated >= since)
            .Select(a => a.Id)
            .ToList()
            .ToHashSet();

        var outputs = db.ActivitySet
            .Where(a => a.PreviousActivity != null && a.PreviousActivity.DateCreated >= since
                        && a.ActivityState != ActivityState.CANCEL
                        && a.DefaultActivity != null && a.DefaultActivity.StepOperation == StepOperation.AI_ASSESSMENT)
            .OrderBy(a => a.DateCreated)
            .Select(a => new { CallId = a.PreviousActivity.Id, Output = a.ActivitySummary })
            .ToList()
            .Where(x => callIds.Contains(x.CallId))
            .GroupBy(x => x.CallId)
            .ToDictionary(g => g.Key, g => g.First().Output);

        var rows = db.ActivityMetricSet
            .Where(x => x.Code == VerdictCode && x.Activity != null && x.Activity.DateCreated >= since)
            .Select(x => new { x.Id, CallId = x.Activity.Id, x.Value })
            .ToList()
            .GroupBy(x => x.CallId)
            .ToDictionary(g => g.Key, g => (g.First().Id, g.First().Value));

        var written = 0;
        foreach (var (callId, output) in outputs)
        {
            if (string.IsNullOrWhiteSpace(output))
                continue;
            var verdict = VerdictOf(output);
            var known = rows.TryGetValue(callId, out var r) ? r : ((Guid Id, string Value)?)null;
            if (known.HasValue && known.Value.Value == verdict)
                continue;

            ActivityMetric row;
            if (known.HasValue)
            {
                var rowId = known.Value.Id;
                row = db.ActivityMetricSet.First(x => x.Id == rowId);
            }
            else
            {
                var call = db.ActivitySet.First(a => a.Id == callId);
                row = db.ActivityMetricSet.Add(new ActivityMetric { Activity = call, Code = VerdictCode, Source = Source, Name = $"Assessment verdict: {call.Name}" });
            }
            row.Value = verdict;
            row.ValueNumber = 0;
            row.CapturedAt = DateTime.Now;
            written++;
        }
        if (written > 0)
            db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"AssessmentMetrics.Backfill: {written} verdict rows written for {callIds.Count} calls ({outputs.Count} assessed)");
        return written;
    }
}

public static class SalesResultsHtml
{

    private const string Ink = "#131b1f";
    private const string Mut = "#55626a";
    private const string Line = "#dfe5e3";
    private const string Brand = "#e9a23b";

    public static string Render(SalesResults.Model m, bool heading = true)
    {
        if (m == null)
            return "";
        var sb = new StringBuilder();
        sb.Append("<div data-sales-results>");
        if (heading)
        {
            sb.Append($"<h3 style=\"font-family:Georgia,serif;font-size:15px;margin:26px 0 2px\">{E(App.Translations.Kpi.ResultsData)}</h3>");
            sb.Append($"<p style=\"margin:0 0 8px;color:{Mut};font-size:12px\">{E(Sub(m))}</p>");
        }

        sb.Append("<div style=\"display:flex;flex-wrap:wrap;gap:10px;margin:8px 0\">");
        sb.Append(Tile(App.Translations.Kpi.RecMatch, $"{m.Total.RecordingMatchShare} %", Texts.Format(App.Translations.Kpi.RecMatchHint, m.Total.RecordingsMatched, m.Total.Recordings, m.Total.RecordingsAutoInquiry)));
        sb.Append(Tile(App.Translations.Kpi.AssessCoverage, $"{m.Total.AssessmentCoverage} %", Texts.Format(App.Translations.Kpi.AssessCoverageHint, m.Total.CallsAssessed, m.Total.CallsWithEvidence)));
        sb.Append(Tile(App.Translations.Kpi.LogCompleteness, $"{m.Total.StageLogCompleteness} %", Texts.Format(App.Translations.Kpi.LogCompletenessHint, m.Total.DealsWithStageLog, m.Total.DealsOnLadder)));
        sb.Append(Tile(App.Translations.Kpi.DealsLost, m.Total.DealsLost.ToString(), Texts.Format(App.Translations.Kpi.StageMovesInWindow, m.Total.StageMoves)));
        sb.Append("</div>");

        sb.Append(Distribution(App.Translations.Kpi.LossReasons, m.Total.LossReasons, App.Translations.Kpi.LossReasonsSource));
        sb.Append(Distribution(App.Translations.Kpi.Verdicts, m.Total.Verdicts,
            Texts.Format(App.Translations.Kpi.VerdictsSource, AssessmentMetrics.VerdictCode)
            + (m.Total.AssessmentsWithoutMetric > 0 ? "; " + Texts.Format(App.Translations.Kpi.VerdictsMissing, m.Total.AssessmentsWithoutMetric) : "")));

        sb.Append(Table(App.Translations.Kpi.ByProduct, m.ByProduct));
        sb.Append(Table(App.Translations.Kpi.BySalesperson, m.ByOwner));
        sb.Append(Ranking(App.Translations.Kpi.TopPartners, m.TopPartners));
        sb.Append(Ranking(App.Translations.Kpi.TopSalespeople, m.TopSalespeople));

        sb.Append("</div>");
        return sb.ToString();
    }

    public static string Sub(SalesResults.Model m)
        => m == null ? "" : Texts.Format(App.Translations.Kpi.ResultsSub, m.From.ToString("d.M.yyyy"), m.To.ToString("d.M.yyyy"));

    private static string Distribution(string title, Dictionary<string, int> dist, string source)
    {
        var sb = new StringBuilder();
        sb.Append($"<h4 style=\"font-size:13px;margin:14px 0 2px\">{E(title)}</h4>");
        sb.Append($"<p style=\"margin:0 0 6px;color:{Mut};font-size:12px\">{E(App.Translations.Kpi.Source)} {E(source)}.</p>");
        if (dist.Count == 0)
        {
            sb.Append($"<p style=\"font-size:12px;color:{Mut}\">{E(App.Translations.Kpi.NothingInWindow)}</p>");
            return sb.ToString();
        }
        var total = dist.Values.Sum();
        sb.Append("<table style=\"border-collapse:collapse;margin:4px 0\">");
        foreach (var kv in dist.OrderByDescending(x => x.Value).ThenBy(x => x.Key))
            sb.Append($"<tr><td style=\"padding:3px 10px 3px 0;font-size:12px\">{E(kv.Key)}</td><td style=\"padding:3px 10px;font-size:12px;text-align:right\">{kv.Value}</td>"
                + $"<td style=\"padding:3px 0;font-size:11px;color:{Mut}\">{(total == 0 ? 0 : Math.Round(100m * kv.Value / total))} %</td></tr>");
        sb.Append("</table>");
        return sb.ToString();
    }

    private static string Table(string title, List<SalesResults.Figures> rows)
    {
        var sb = new StringBuilder();
        sb.Append($"<h4 style=\"font-size:13px;margin:14px 0 2px\">{E(title)}</h4>");
        if (rows.Count == 0)
        {
            sb.Append($"<p style=\"font-size:12px;color:{Mut}\">{E(App.Translations.Kpi.NoRows)}</p>");
            return sb.ToString();
        }
        var cols = new[] { "", App.Translations.Kpi.ColLost, App.Translations.Kpi.ColTopLoss, App.Translations.Kpi.ColRecMatched, App.Translations.Kpi.ColAssessed, App.Translations.Kpi.ColStageLog };
        sb.Append("<table style=\"width:100%;border-collapse:collapse;margin:4px 0\"><thead><tr>");
        for (var i = 0; i < cols.Length; i++)
            sb.Append($"<th style=\"padding:6px 8px;border-bottom:2px solid {Line};font-size:11px;text-transform:uppercase;letter-spacing:.05em;color:{Mut};text-align:{(i == 0 ? "left" : "right")}\">{E(cols[i])}</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var f in rows)
        {
            var top = f.LossReasons.Count == 0 ? "-" : f.LossReasons.OrderByDescending(x => x.Value).First().Key;
            sb.Append($"<tr style=\"border-bottom:1px solid {Line}\"><td style=\"padding:6px 8px;font-size:12px\">{E(f.Label)}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{f.DealsLost}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{E(top)}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{f.RecordingsMatched}/{f.Recordings} ({f.RecordingMatchShare} %)</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{f.CallsAssessed}/{f.CallsWithEvidence} ({f.AssessmentCoverage} %)</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{f.DealsWithStageLog}/{f.DealsOnLadder} ({f.StageLogCompleteness} %)</td></tr>");
        }
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    private static string Ranking(string title, List<Leaderboard.Row> rows)
    {
        var sb = new StringBuilder();
        sb.Append($"<h4 style=\"font-size:13px;margin:14px 0 2px\">{E(title)}</h4>");
        sb.Append($"<p style=\"margin:0 0 6px;color:{Mut};font-size:12px\">{E(App.Translations.Kpi.RankingSource)}</p>");
        if (rows == null || rows.Count == 0)
        {
            sb.Append($"<p style=\"font-size:12px;color:{Mut}\">{E(App.Translations.Kpi.NothingInWindow)}</p>");
            return sb.ToString();
        }
        var cols = new[] { "#", "", App.Translations.Kpi.ColUnits, App.Translations.Kpi.ColRevenue, App.Translations.Kpi.ColWon };
        sb.Append("<table style=\"width:100%;border-collapse:collapse;margin:4px 0\"><thead><tr>");
        for (var i = 0; i < cols.Length; i++)
            sb.Append($"<th style=\"padding:6px 8px;border-bottom:2px solid {Line};font-size:11px;text-transform:uppercase;letter-spacing:.05em;color:{Mut};text-align:{(i <= 1 ? "left" : "right")}\">{E(cols[i])}</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var r in rows.Take(Leaderboard.Shown))
            sb.Append($"<tr style=\"border-bottom:1px solid {Line}\"><td style=\"padding:6px 8px;font-size:12px;color:{Mut}\">{r.Rank}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px\">{E(r.Name == "" ? App.Translations.Kpi.NoName : r.Name)}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{r.Units}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{E(r.RevenueText)}</td>"
                + $"<td style=\"padding:6px 8px;font-size:12px;text-align:right\">{r.Deals}</td></tr>");
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    private static string Tile(string label, string value, string hint) =>
        $"<div style=\"flex:1 1 170px;padding:12px 14px;background:#fff;border:1px solid {Line};border-left:4px solid {Brand};border-radius:8px\">"
        + $"<div style=\"font-size:11px;text-transform:uppercase;letter-spacing:.06em;color:{Mut}\">{E(label)}</div>"
        + $"<div style=\"font-family:Georgia,serif;font-size:22px;font-weight:800;color:{Ink}\">{E(value)}</div>"
        + $"<div style=\"font-size:11px;color:{Mut}\">{E(hint)}</div></div>";

    private static string E(string s) => Html.E(s);
}
