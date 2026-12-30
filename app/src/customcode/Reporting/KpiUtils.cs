namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class KpiUtils
{

    public const int StaleDaysRed = 14;
    public const int StaleDaysAmber = 7;

    public const int MaxStayRepeats = 2;

    public const string NoCurrency = "(no currency)";

    public sealed class KpiFilter
    {
        public Product Product;
        public AppUser Owner;
        public DateTime? From, To;

        public Tenant Tenant;

        public Territory Territory;

        public DealKind DealKind;

        public bool DefaultToNewBusiness;

        public bool IncludeProductFamily = true;

        public bool ScopesRecords { get { return Product != null || Owner != null || Territory != null || DealKind != null || DefaultToNewBusiness; } }

        public DateTime? Today;

        public DateTime? Week;
    }

    internal static bool InTenant(Tenant filter, Tenant own) => filter != null && own?.Id == filter.Id;

    public struct TargetRow
    {
        public Guid? ProductId, OwnerId, TenantId;
        public DateTime From, To;
        public decimal Amount;
        public string Currency;
    }

    public static Func<AppDatabase, IEnumerable<TargetRow>> TargetSource = ReadSalesTargets;

    private static IEnumerable<TargetRow> ReadSalesTargets(AppDatabase db)
    {
        if (db == null)
            yield break;

        List<SalesTarget> rows;
        try
        {
            rows = db.SalesTargetSet.ToList();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"KpiUtils: sales targets could not be read ({ex.Message}); the report runs without a plan.");
            yield break;
        }

        foreach (var target in rows)
        {
            if (!target.PeriodFrom.HasValue || !target.PeriodTo.HasValue)
            {
                App.Log.Info($"KpiUtils: sales target '{target.Name}' has no period, skipping it.");
                continue;
            }

            yield return new TargetRow
            {
                ProductId = target?.Product?.Id,
                OwnerId = target?.Owner?.Id,
                TenantId = target?.Tenant?.Id,
                From = target.PeriodFrom.Value.Date,
                To = target.PeriodTo.Value.Date.AddDays(1).AddTicks(-1),
                Amount = target.Amount,
                Currency = target?.Currency?.Code ?? NoCurrency,
            };
        }
    }

    public sealed class DealHealth
    {
        public Deal Deal;
        public string Color = "green";
        public List<string> Reasons = new List<string>();
        public int DaysSinceLastActivity;
        public int StayCount;
        public bool HasNextStep;
        public string Currency = NoCurrency;
        public string OwnerName = "";
    }

    public sealed class KpiWindow
    {
        public string Label;
        public DateTime From, To;
        public int Days;

        public int InquiriesCreated;
        public List<SourceResult> Sources = new List<SourceResult>();

        public int CallsDone, CallsWithEvidence, CallsWithAudioNoEvidence;
        public decimal EvidenceShare;

        public int QualificationCalls, QualificationNext, QualificationLost, QualificationNoResponse;
        public decimal QualToNextShare, DisqualificationShare;

        public int CallsWithoutStage;

        public int StageMovesForward, StageMovesBackward;
        public int DealsWon, DealsLost;
        public Dictionary<string, decimal> WonValueByCurrency = new Dictionary<string, decimal>();

        public int OffersIssued;
        public decimal OfferWinShare;

        public bool StageLogCoversWindow;
        public int StageLogDaysCovered;
    }

    public sealed class StageRow
    {
        public string Stage, StageCode;
        public int Rank;
        public long Probability;

        public int DealsInStage;
        public Dictionary<string, decimal> ValueByCurrency = new Dictionary<string, decimal>();

        public int MovedOn, Lost;
        public decimal ConversionShare;

        public int MedianDaysInStage;

        public int DealsWithKnownEntry;
    }

    public sealed class KpiSnapshot
    {
        public int DealsActive, DealsWithoutNextStep, DealsStale, DealsWithoutValue;
        public int ActivitiesOverdue;

        public Dictionary<string, decimal> PipelineByCurrency = new Dictionary<string, decimal>();
        public Dictionary<string, decimal> WeightedPipelineByCurrency = new Dictionary<string, decimal>();

        public Dictionary<string, decimal> WeightedWithEvidenceByCurrency = new Dictionary<string, decimal>();

        public List<StageRow> Funnel = new List<StageRow>();
        public List<DealHealth> Red = new List<DealHealth>();
        public List<DealHealth> Amber = new List<DealHealth>();
    }

    public enum SegmentKind { Product, ProductFamily, NoProduct, Owner }

    public sealed class KpiSegment
    {
        public string Label;
        public SegmentKind Kind;

        public Guid? OwnerId;

        public int PlannedNextWeek;

        public string Currency = "";

        public int DealsActive, DealsWithoutNextStep, DealsStale, DealsWithoutValue;
        public Dictionary<string, decimal> WeightedPipelineByCurrency = new Dictionary<string, decimal>();

        public int StageMovesForward, OffersIssued, DealsWon, DealsLost;
        public decimal WonValue;
        public int CallsDone, CallsWithEvidence;
        public decimal EvidenceShare, OfferWinShare;

        public bool HasTarget;
        public decimal Target;
    }

    public sealed class KpiForecast
    {
        public string Currency;

        public bool HasTarget;
        public decimal Target;
        public DateTime TargetFrom, TargetTo;

        public decimal Won;
        public decimal Weighted;

        public decimal Commit, Probable, Early;

        public int DealsCounted, DealsWithoutValue;
    }

    public sealed class WonDeal
    {
        public Guid DealId;
        public DateTime At;
        public string Currency = NoCurrency;
        public decimal Value;
    }

    public sealed class ConversionRow
    {
        public string Stage = "", StageCode = "";
        public int Entered, MovedOn, Lost, Still;
        public decimal ConversionShare;
    }

    public sealed class PlanMonth
    {
        public DateTime Month;
        public decimal Plan, Won;
        public bool HasPlan;
    }

    public const int ConversionMonths = 12;

    public sealed class KpiModel
    {
        public KpiFilter Filter;
        public DateTime ComputedAt;
        public string ProductLabel = "", OwnerLabel = "";

        public KpiWindow Period, Previous;
        public KpiSnapshot Now = new KpiSnapshot();

        public string CompanyCurrency = "";

        public DateTime NextWeekFrom, NextWeekTo, LastWeekFrom, LastWeekTo;

        public bool PickedWeek;

        public bool WholeHistory;
        public List<Activity> NextWeekPlan = new List<Activity>();
        public List<Deal> LastWeekWon = new List<Deal>();
        public List<Deal> LastWeekLost = new List<Deal>();

        public HashSet<Guid> NewCustomerDeals = new HashSet<Guid>();

        public List<Deal> LostInPeriod = new List<Deal>();
        public Dictionary<Guid, DateTime> LostAt = new Dictionary<Guid, DateTime>();

        public int UnassignedActiveDeals;

        public List<KpiSegment> Products = new List<KpiSegment>();
        public List<KpiSegment> Owners = new List<KpiSegment>();
        public List<KpiForecast> Forecasts = new List<KpiForecast>();

        public DateTime? StageLogEarliest;
        public int CallsNotOnDeal;
        public int DealsInWonStageWithoutLog;

        public List<WonDeal> WonInPeriod = new List<WonDeal>();

        public int NewCustomersInPeriod;

        public List<ConversionRow> Conversion = new List<ConversionRow>();
        public DateTime ConversionFrom;

        public List<PlanMonth> PlanMonths = new List<PlanMonth>();

        public SalesResults.Model Results;

        public IEnumerable<KpiWindow> Windows
        {
            get
            {
                yield return Period;
                if (Previous != null) yield return Previous;
            }
        }
    }

    public readonly record struct InquiryFact(string Source, bool Qualified, string Stage, string Currency, decimal Value);

    public sealed class SourceResult
    {

        public string Source = "";
        public int Received, Waiting, Qualified, Discarded, Won;
        public Dictionary<string, decimal> WonValueByCurrency = new Dictionary<string, decimal>();

        public string Label => Source == "" ? App.Translations.Kpi.NoSource : Source;
    }

    public static List<SourceResult> SourcesOf(IEnumerable<InquiryFact> inquiries)
    {
        var bySource = new Dictionary<string, SourceResult>(StringComparer.Ordinal);
        foreach (var i in inquiries)
        {
            var name = string.IsNullOrWhiteSpace(i.Source) ? "" : i.Source.Trim();
            if (!bySource.TryGetValue(name, out var r))
                bySource[name] = r = new SourceResult { Source = name };
            r.Received++;
            var won = i.Stage == DealStage._7WON.Code;
            if (i.Qualified || won) r.Qualified++;
            else if (i.Stage == DealStage._9LOST.Code) r.Discarded++;
            else r.Waiting++;
            if (!won) continue;
            r.Won++;
            Add(r.WonValueByCurrency, i.Currency, i.Value);
        }
        return bySource.Values
            .OrderBy(r => r.Source == "" ? 1 : 0)
            .ThenByDescending(r => r.Received)
            .ThenBy(r => r.Source, StringComparer.Ordinal)
            .ToList();
    }

    internal static readonly DealStage[] FinalStages = { DealStage._7WON, DealStage._9LOST, DealStage._8MERGED };

    private static readonly DealStage[] LadderStages =
    {
        DealStage._1SCREENING, DealStage._2DEMO, DealStage._3TRIAL,
        DealStage._4SALES, DealStage._5FOLLOWUP, DealStage._6CONTRACT,
    };

    internal sealed class Act
    {
        public Guid Id;
        public ActivityType Type;
        public ActivityState ActivityState;
        public DealStage DealStage;
        public DateTime DateCreated;
        public DateTime? PlannedTo;
        public Guid? DealId, ContactId, AssignedToId;
        public Guid? TenantId, DealTenantId;
        public bool IsOnInquiryDeal;

        public bool IsOnRecordingInquiry;

        public bool IsCall => Type == ActivityType.PhoneCall || Type == ActivityType.Meeting;

        public Guid? OwnTenantId => DealId.HasValue ? DealTenantId : TenantId;
    }

    internal static Act[] Acts(IQueryable<Activity> query)
    {
        return query
            .OrderBy(a => a.Id)
            .Select(a => new
            {
                a.Id,
                a.Type,
                a.ActivityState,
                a.DealStage,
                a.DateCreated,
                a.PlannedTo,
                DealId = a.Deal != null ? a.Deal.Id : (Guid?)null,
                ContactId = a.Contact != null ? a.Contact.Id : (Guid?)null,
                AssignedToId = a.AssignedTo != null ? a.AssignedTo.Id : (Guid?)null,
                TenantId = a.Tenant != null ? a.Tenant.Id : (Guid?)null,
                DealTenantId = a.Deal != null && a.Deal.Tenant != null ? a.Deal.Tenant.Id : (Guid?)null,
                IsOnInquiryDeal = a.Deal != null && a.Deal.DealStage == DealStage._0NONE,
                IsUnqualified = a.Deal != null && a.Deal.QualifiedAt == null,
                SourceName = a.Deal != null && a.Deal.InquirySource != null ? a.Deal.InquirySource.Name : null,
                SourceDetail = a.Deal != null ? a.Deal.SourceDetail : null,
            })
            .AsEnumerable()
            .Select(a => new Act
            {
                Id = a.Id,
                Type = a.Type,
                ActivityState = a.ActivityState,
                DealStage = a.DealStage,
                DateCreated = a.DateCreated,
                PlannedTo = a.PlannedTo,
                DealId = a.DealId,
                ContactId = a.ContactId,
                AssignedToId = a.AssignedToId,
                TenantId = a.TenantId,
                DealTenantId = a.DealTenantId,
                IsOnInquiryDeal = a.IsOnInquiryDeal,
                IsOnRecordingInquiry = a.IsUnqualified && (IsRecordingSource(a.SourceName) || IsRecordingSource(a.SourceDetail)),
            })
            .ToArray();
    }

    private static bool IsRecordingSource(string source) => (source ?? "").Contains("/ recording");

    internal struct CallFlag
    {
        public bool Evidence, Recording;
    }

    internal static Dictionary<Guid, CallFlag> CallFlags(AppDatabase db, IQueryable<Activity> calls)
    {
        return calls.ToArray().ToDictionary(c => c.Id, c => new CallFlag
        {
            Evidence = ActivityEvidence.HasCallEvidence(db, c),
            Recording = ActivityEvidence.HasAnyRecording(db, c),
        });
    }

    internal static bool InTenantId(Tenant filter, Guid? ownId)
    {
        return filter != null && ownId == filter.Id;
    }

    private struct StageMove
    {
        public Guid DealId;
        public DateTime At;
        public DealStage From, To;
    }

    private sealed class Source
    {
        public AppDatabase Db;
        public KpiFilter Filter;
        public DateTime Now;

        public Act[] Activities;
        public Dictionary<Guid, bool> Evidence = new Dictionary<Guid, bool>();
        public Dictionary<Guid, bool> AudioOnly = new Dictionary<Guid, bool>();

        public Dictionary<Guid, CallFlag> CallFlags;

        public Deal[] Deals;
        public Dictionary<Guid, Deal> DealById = new Dictionary<Guid, Deal>();

        public Dictionary<Guid, decimal> EvidenceRatio = new Dictionary<Guid, decimal>();

        public Dictionary<Guid, List<DealProducts.ItemValue<Guid?>>> ValueByProduct = new Dictionary<Guid, List<DealProducts.ItemValue<Guid?>>>();
        public Dictionary<Guid, Act[]> ActsByDeal = new Dictionary<Guid, Act[]>();

        public Product[] Products;
        public Dictionary<Guid, Product[]> ChildrenByRoot = new Dictionary<Guid, Product[]>();

        public Deal[] Inquiries;
        public GeneratedDocument[] Offers;
        public HashSet<Guid> DealsWithDraft = new HashSet<Guid>();
        public StageMove[] StageLog;

        public Dictionary<Guid, StageMove[]> StageLogByDeal = new Dictionary<Guid, StageMove[]>();
        public DateTime? StageLogEarliest;

        public HashSet<Guid> ProductScope;

        public Deal[] TenantDeals;
        public Dictionary<Guid, Deal> TenantDealById;
        public Act[] AllActivities;

        public Dictionary<Guid, DateTime> FirstWonAt = new Dictionary<Guid, DateTime>();
    }

    public static KpiModel Compute(AppDatabase db, KpiFilter filter)
    {
        filter = filter ?? new KpiFilter();
        var now = DateTime.Now;

        var m = new KpiModel
        {
            Filter = filter,
            ComputedAt = now,
            ProductLabel = filter.Product == null ? "" : (filter.Product.Name ?? ""),
            OwnerLabel = filter.Owner == null ? "" : (filter.Owner.Name ?? ""),
        };

        var period = ReportPeriod.Resolve(filter.From, filter.To, now);
        var previous = ReportPeriod.Previous(period.From, period.To, now);
        m.WholeHistory = ReportPeriod.IsWholeHistory(period.From);
        m.Period = NewWindow(m.WholeHistory
            ? Texts.Format(App.Translations.Kpi.WholeHistoryLabel, period.To.ToString("d.M.yyyy", System.Globalization.CultureInfo.InvariantCulture))
            : ReportPeriod.Label(period.From, period.To), period.From, period.To);
        m.Previous = NewWindow(ReportPeriod.Label(previous.From, previous.To), previous.From, previous.To);

        var today = filter.Today ?? now;
        var next = ReportPeriod.NextWeek(today);
        var last = ReportPeriod.LastWeek(today);
        if (filter.Week.HasValue)
        {
            m.PickedWeek = true;
            next = ReportPeriod.Week(filter.Week.Value);
            last = next;
        }
        m.NextWeekFrom = next.From;
        m.NextWeekTo = next.To;
        m.LastWeekFrom = last.From;
        m.LastWeekTo = last.To;

        var s = Load(db, filter, now, m.Period.From, m.Period.To, m);

        foreach (var w in m.Windows)
            FillWindow(w, s);

        FillSnapshot(m, s);
        m.CompanyCurrency = CompanyCurrencyOf(filter.Tenant, s);
        m.Products.AddRange(BuildProductSegments(s, m.Period));
        m.Owners.AddRange(BuildOwnerSegments(s, m.Period));
        m.UnassignedActiveDeals = s.Deals.Count(d => IsActive(d) && d.Owner == null);
        m.Forecasts.AddRange(BuildForecasts(s, m));
        FillWeek(m, s);
        FillLosses(m, s);
        FillWins(m, s);
        FillConversion(m, s);
        FillPlanMonths(m, s);

        try
        {
            m.Results = SalesResults.Compute(db, filter.Product, filter.Owner,
                m.Period.From, m.Period.To, filter.Tenant, filter.Territory,
                new SalesResults.Preloaded
                {
                    Deals = s.Deals.ToList(),
                    Log = s.StageLog.Select(x => (x.DealId, x.From, x.To, x.At)).ToList(),
                    Activities = s.AllActivities,
                    CallFlags = s.CallFlags,
                });
        }
        catch (Exception ex)
        {
            App.Log.Warning($"KpiUtils: the results data could not be computed ({ex.Message}); the report runs without them.");
        }

        return m;
    }

    public static KpiModel Compute(AppDatabase db, DateTime from, DateTime to)
    {
        return Compute(db, new KpiFilter { From = from, To = to });
    }

    private static KpiWindow NewWindow(string label, DateTime from, DateTime to)
    {
        return new KpiWindow
        {
            Label = label,
            From = from,
            To = to,
            Days = Math.Max(1, (int)Math.Round((to - from).TotalDays)),
        };
    }

    private static Source Load(AppDatabase db, KpiFilter filter, DateTime now,
        DateTime earliest, DateTime latest, KpiModel m)
    {
        var s = new Source { Db = db, Filter = filter, Now = now };

        s.Products = db.ProductSet.AsEnumerable().ToArray();
        s.ChildrenByRoot = s.Products
            .Where(p => p.ParentProduct != null)
            .GroupBy(p => p.ParentProduct.Id)
            .ToDictionary(g => g.Key, g => g.ToArray());
        s.ProductScope = ProductScope(filter, s.ChildrenByRoot);

        var tenant = filter.Tenant;
        var allTenants = tenant == null;

        IQueryable<Deal> dealQuery = db.DealSet.Where(d => d.QualifiedAt != null && d.DealStage != DealStage._8MERGED)
            .Include(d => d.Tenant).Include(d => d.Product).Include(d => d.Owner)
            .Include(d => d.Company).Include(d => d.Territory);
        if (!allTenants)
            dealQuery = dealQuery.Where(d => d.Tenant == tenant);
        s.Deals = dealQuery.ToArray()
            .Where(d => InTenant(filter.Tenant, d.Tenant))
            .ToArray();

        s.TenantDeals = s.Deals;
        s.Deals = s.TenantDeals.Where(d => InScope(d, filter, s.ProductScope)).ToArray();
        foreach (var d in s.Deals)
            s.DealById[d.Id] = d;

        IQueryable<DealItem> itemQuery = db.DealItemSet.Where(i => i.Deal.QualifiedAt != null && i.Deal.DealStage != DealStage._8MERGED);
        if (!allTenants)
            itemQuery = itemQuery.Where(i => i.Deal.Tenant == tenant);
        try
        {
            s.ValueByProduct = ValueByProduct(itemQuery, s.DealById);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"KpiUtils: the items of the deals could not be read ({ex.Message}); every deal counts for its main product.");
        }

        try
        {
            s.EvidenceRatio = StageCriteria.EvidenceRatiosFor(db, s.Deals.Where(IsActive));
        }
        catch (Exception ex)
        {
            App.Log.Warning($"KpiUtils: the stage criteria of the deals could not be read ({ex.Message}); the forecast with evidence equals the weighted pipeline.");
        }

        IQueryable<Activity> actQuery = db.ActivitySet
            .Where(a => a.ActivityState != ActivityState.CANCEL);
        if (!allTenants)
            actQuery = actQuery.Where(a => a.Tenant == tenant || (a.Deal != null && a.Deal.Tenant == tenant));
        var acts = Acts(actQuery)
            .Where(a => InTenantId(filter.Tenant, a.OwnTenantId))
            .ToArray();

        s.ActsByDeal = acts
            .Where(a => a.DealId.HasValue)
            .GroupBy(a => a.DealId.Value)
            .ToDictionary(g => g.Key, g => g.ToArray());

        s.Activities = filter.ScopesRecords
            ? acts.Where(a => IsOnScopedDeal(a, s)).ToArray()
            : acts;
        s.AllActivities = acts;

        m.CallsNotOnDeal = acts.Count(a => IsCall(a)
            && a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI
            && a.DateCreated >= earliest && a.DateCreated <= latest
            && !a.DealId.HasValue);

        s.CallFlags = CallFlags(db, actQuery.Where(a => (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
            && a.DateCreated >= earliest && a.DateCreated <= latest));
        foreach (var call in s.Activities.Where(a => IsCall(a)
            && a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI
            && a.DateCreated >= earliest && a.DateCreated <= latest))
        {
            s.CallFlags.TryGetValue(call.Id, out var f);
            s.Evidence[call.Id] = f.Evidence;
            s.AudioOnly[call.Id] = !f.Evidence && f.Recording;
        }

        IQueryable<Deal> inquiryQuery = db.DealSet
            .Where(d => d.DateCreated >= earliest && d.DealStage != DealStage._8MERGED)
            .Include(d => d.Tenant).Include(d => d.InquirySource).Include(d => d.Product).Include(d => d.Owner)
            .Include(d => d.Territory);
        if (!allTenants)
            inquiryQuery = inquiryQuery.Where(d => d.Tenant == tenant);
        s.Inquiries = inquiryQuery
            .ToArray()
            .Where(d => InTenant(filter.Tenant, d.Tenant))
            .Where(d => InScope(d, filter, s.ProductScope))
            .ToArray();

        var offerType = StepRunner.FindTypeByName(db, "Offer");
        IQueryable<GeneratedDocument> offerQuery = db.GeneratedDocumentSet

            .Where(o => o.DocumentNumber != null && o.DocumentNumber != "" && o.DocumentStatus != DocumentStatus.NEW)
            .Include(o => o.DocumentType)
            .Include(o => o.Deal.Tenant);
        if (!allTenants)
            offerQuery = offerQuery.Where(o => o.Deal != null && o.Deal.Tenant == tenant);
        s.DealsWithDraft = db.GeneratedDocumentSet
            .Where(o => o.Deal != null && (allTenants || o.Deal.Tenant == tenant) && o.DocumentStatus == DocumentStatus.NEW)
            .Select(o => o.Deal.Id).Distinct().ToList().ToHashSet();
        s.Offers = offerQuery
            .ToArray()
            .Where(o => o.DocumentType == null || offerType == null
                     || o.DocumentType.Id == offerType.Id)
            .Where(o => o.Deal != null && InTenant(filter.Tenant, o.Deal.Tenant))
            .Where(o => !filter.ScopesRecords || IsOnScopedDeal(o, s))
            .ToArray();

        IQueryable<DealStageLog> logQuery = db.DealStageLogSet;
        if (!allTenants)
            logQuery = logQuery.Where(l => l.Deal != null && l.Deal.Tenant == tenant);
        var log = logQuery
            .Select(l => new
            {
                DealId = l.Deal != null ? l.Deal.Id : (Guid?)null,
                l.DateCreated,
                l.FromStage,
                l.ToStage,
            })
            .ToArray();
        s.StageLogEarliest = log.Length == 0 ? (DateTime?)null : log.Min(l => l.DateCreated);
        m.StageLogEarliest = s.StageLogEarliest;

        s.StageLog = log
            .Where(x => x.DealId.HasValue && s.DealById.ContainsKey(x.DealId.Value))
            .Select(x => new StageMove
            {
                DealId = x.DealId.Value,
                At = x.DateCreated,
                From = x.FromStage,
                To = x.ToStage,
            })
            .ToArray();

        foreach (var row in log)
        {
            if (row.ToStage != DealStage._7WON || !row.DealId.HasValue)
                continue;
            var dealId = row.DealId.Value;
            if (!s.FirstWonAt.TryGetValue(dealId, out var at) || row.DateCreated < at)
                s.FirstWonAt[dealId] = row.DateCreated;
        }

        s.StageLogByDeal = s.StageLog
            .GroupBy(x => x.DealId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.At).ToArray());

        var wonWithLog = new HashSet<Guid>(s.StageLog
            .Where(x => x.To == DealStage._7WON)
            .Select(x => x.DealId));
        m.DealsInWonStageWithoutLog = s.Deals.Count(d => d.DealStage == DealStage._7WON
            && !wonWithLog.Contains(d.Id));

        return s;
    }

    private static void FillWindow(KpiWindow w, Source s)
    {
        var inWindow = s.Activities.Where(a => a.DateCreated >= w.From && a.DateCreated <= w.To).ToArray();

        var inquiries = s.Inquiries.Where(d => d.DateCreated >= w.From && d.DateCreated <= w.To).ToArray();
        w.InquiriesCreated = inquiries.Length;
        w.Sources = SourcesOf(inquiries.Select(d => new InquiryFact(
            d.InquirySource?.Name, d.QualifiedAt.HasValue, d.DealStage?.Code ?? "", CurrencyOf(d), AnnualValue(d))));

        var calls = inWindow.Where(a => IsCall(a) && a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI).ToArray();
        w.CallsDone = calls.Length;
        w.CallsWithEvidence = calls.Count(a => Flag(s.Evidence, a.Id));
        w.CallsWithAudioNoEvidence = calls.Count(a => Flag(s.AudioOnly, a.Id));
        w.EvidenceShare = Share(w.CallsWithEvidence, w.CallsDone);

        var qual = calls.Where(a => a.DealStage == DealStage._1SCREENING).ToArray();
        w.CallsWithoutStage = calls.Count(a => a.DealStage == null || a.DealStage == DealStage._0NONE);
        w.QualificationCalls = qual.Length;
        w.QualificationNext = qual.Count(a => a.ActivityState == ActivityState.NEXT);
        w.QualificationLost = qual.Count(a => a.ActivityState == ActivityState.LOST);
        w.QualificationNoResponse = qual.Count(a => a.ActivityState == ActivityState.NORESPONSE);
        w.QualToNextShare = Share(w.QualificationNext, w.QualificationCalls);
        w.DisqualificationShare = Share(w.QualificationLost, w.QualificationCalls);

        w.OffersIssued = s.Offers.Count(o => o.DateCreated >= w.From && o.DateCreated <= w.To);

        var moves = s.StageLog.Where(x => x.At >= w.From && x.At <= w.To).ToArray();

        w.StageMovesForward = moves.Count(x => IsStageMoveForward(x.From, x.To));
        w.StageMovesBackward = moves.Count(x => IsStageMoveBackward(x.From, x.To));

        w.DealsWon = moves.Where(x => x.To == DealStage._7WON).Select(x => x.DealId).Distinct().Count();
        w.DealsLost = moves.Where(x => IsDealLoss(x.From, x.To)).Select(x => x.DealId).Distinct().Count();

        foreach (var id in moves.Where(x => x.To == DealStage._7WON).Select(x => x.DealId).Distinct())
        {
            Deal d;
            if (!s.DealById.TryGetValue(id, out d))
                continue;
            Add(w.WonValueByCurrency, CurrencyOf(d), AnnualValue(d));
        }

        w.OfferWinShare = Share(w.DealsWon, w.OffersIssued);

        var logFrom = s.StageLogEarliest;
        w.StageLogCoversWindow = logFrom.HasValue && logFrom.Value <= w.From;
        w.StageLogDaysCovered = !logFrom.HasValue
            ? 0
            : Math.Max(0, Math.Min(w.Days, (int)Math.Round((w.To - Later(w.From, logFrom.Value)).TotalDays)));
    }

    private static void FillSnapshot(KpiModel m, Source s)
    {
        foreach (var d in s.Deals.Where(IsActive))
        {
            m.Now.DealsActive++;

            var currency = CurrencyOf(d);
            var value = AnnualValue(d);
            if (value <= 0m) m.Now.DealsWithoutValue++;

            Add(m.Now.PipelineByCurrency, currency, value);
            Add(m.Now.WeightedPipelineByCurrency, currency, Weighted(d, value));
            Add(m.Now.WeightedWithEvidenceByCurrency, currency,
                Weighted(d, value) * (s.EvidenceRatio.TryGetValue(d.Id, out var evidence) ? evidence : 1m));

            var h = Health(d, DealActs(s, d), s.DealsWithDraft.Contains(d.Id));
            h.Currency = currency;
            h.OwnerName = OwnerName(d);
            if (!h.HasNextStep) m.Now.DealsWithoutNextStep++;
            if (h.DaysSinceLastActivity >= StaleDaysRed) m.Now.DealsStale++;
            if (h.Color == "red") m.Now.Red.Add(h);
            else if (h.Color == "amber") m.Now.Amber.Add(h);
        }

        m.Now.Red = m.Now.Red.OrderByDescending(x => x.DaysSinceLastActivity).ToList();
        m.Now.Amber = m.Now.Amber.OrderByDescending(x => x.DaysSinceLastActivity).ToList();

        m.Now.ActivitiesOverdue = s.Activities.Count(a => a.PlannedTo.HasValue
            && a.PlannedTo.Value < s.Now
            && a.ActivityState == ActivityState.NEW
            && !a.IsOnInquiryDeal);

        FillFunnel(m, s);
    }

    private static void FillFunnel(KpiModel m, Source s)
    {

        var w = m.Period;
        var moves = s.StageLog.Where(x => x.At >= w.From && x.At <= w.To).ToArray();
        var active = s.Deals.Where(IsActive).ToArray();

        foreach (var stage in LadderStages)
        {
            var here = active.Where(d => d.DealStage == stage).ToArray();
            var row = new StageRow
            {

                Stage = s.Filter.Product != null
                    ? StageNames.For(s.Filter.Product, stage)
                    : StageNames.ColumnText(stage.Name, here.Select(d => StageNames.For(d.Product, stage))),
                StageCode = stage.Code,
                Rank = Rank(stage),
                Probability = stage.Probability,
                DealsInStage = here.Length,
            };

            foreach (var d in here)
                Add(row.ValueByCurrency, CurrencyOf(d), AnnualValue(d));

            var leaving = moves.Where(x => x.From == stage).ToArray();
            row.MovedOn = leaving.Count(x => Rank(x.To) > row.Rank);
            row.Lost = leaving.Count(x => x.To == DealStage._9LOST);
            row.ConversionShare = Share(row.MovedOn, row.MovedOn + row.Lost);

            var ages = new List<int>();
            foreach (var d in here)
            {
                StageMove[] mine;
                if (!s.StageLogByDeal.TryGetValue(d.Id, out mine))
                    continue;

                var entered = mine.Where(x => x.To == stage).Select(x => (DateTime?)x.At).FirstOrDefault();
                if (entered.HasValue)
                    ages.Add(Math.Max(0, (int)Math.Floor((s.Now - entered.Value).TotalDays)));
            }
            row.DealsWithKnownEntry = ages.Count;
            row.MedianDaysInStage = Median(ages);

            m.Now.Funnel.Add(row);
        }
    }

    private static Dictionary<Guid, List<DealProducts.ItemValue<Guid?>>> ValueByProduct(IQueryable<DealItem> items, Dictionary<Guid, Deal> deals)
    {
        var result = new Dictionary<Guid, List<DealProducts.ItemValue<Guid?>>>();
        var anyOther = items.Any(i => (i.Product != null && (i.Deal.Product == null || i.Product.Id != i.Deal.Product.Id))
            || (i.Product == null && i.PriceItem != null));
        if (!anyOther)
            return result;

        var rows = items
            .Select(i => new
            {
                DealId = i.Deal.Id,
                ProductId = i.Product != null ? i.Product.Id : (Guid?)null,
                RowProductId = i.PriceItem != null && i.PriceItem.Product != null ? i.PriceItem.Product.Id : (Guid?)null,
                TierProductId = i.PriceItem != null && i.PriceItem.PriceTier.Product != null ? i.PriceItem.PriceTier.Product.Id : (Guid?)null,
                i.PriceItemType,
                i.Recurring,
                i.Price,
                i.From,
                i.Count,
            })
            .ToArray();

        foreach (var g in rows.GroupBy(r => r.DealId))
        {
            if (!deals.TryGetValue(g.Key, out var deal))
                continue;
            var main = deal.Product?.Id;
            var parts = DealProducts.Split(AnnualValue(deal), main, g.Select(r => new DealProducts.ItemValue<Guid?>(
                r.ProductId ?? r.RowProductId ?? r.TierProductId ?? main,
                DealUtils.DealValueUtils.AnnualValue(r.PriceItemType?.Code, r.Recurring, r.Price, r.From, r.Count))));
            if (parts.Count > 1 || parts[0].Product != main)
                result[g.Key] = parts;
        }
        return result;
    }

    internal sealed class ProductValues
    {
        public readonly Dictionary<Guid, Dictionary<Guid, decimal>> ByProduct = new Dictionary<Guid, Dictionary<Guid, decimal>>();
        public readonly Dictionary<Guid, decimal> NoProduct = new Dictionary<Guid, decimal>();

        public Dictionary<Guid, decimal> Of(Guid? product)
        {
            if (!product.HasValue)
                return NoProduct;
            if (!ByProduct.TryGetValue(product.Value, out var known))
                ByProduct[product.Value] = known = new Dictionary<Guid, decimal>();
            return known;
        }
    }

    internal static ProductValues ValuesByProduct(IEnumerable<(Guid Deal, Guid? Main, decimal Value)> deals,
        IReadOnlyDictionary<Guid, List<DealProducts.ItemValue<Guid?>>> split, Func<Guid, bool> isProduct)
    {
        var values = new ProductValues();
        foreach (var d in deals)
        {
            var own = values.Of(d.Main);
            if (!own.ContainsKey(d.Deal))
                own[d.Deal] = 0m;
            if (split == null || !split.TryGetValue(d.Deal, out var parts))
                parts = new List<DealProducts.ItemValue<Guid?>> { new DealProducts.ItemValue<Guid?>(d.Main, d.Value) };
            foreach (var part in parts)
            {
                var known = part.Product.HasValue && (isProduct == null || isProduct(part.Product.Value));
                var into = values.Of(known ? part.Product : d.Main);
                into[d.Deal] = (into.TryGetValue(d.Deal, out var had) ? had : 0m) + part.Value;
            }
        }
        return values;
    }

    private static List<KpiSegment> BuildProductSegments(Source s, KpiWindow w)
    {
        var rows = new List<KpiSegment>();
        var productById = new Dictionary<Guid, Product>();
        foreach (var p in s.Products)
            productById[p.Id] = p;

        var values = ValuesByProduct(s.Deals.Select(d => (d.Id, d.Product?.Id, AnnualValue(d))), s.ValueByProduct, productById.ContainsKey);

        var ownDeals = s.Deals
            .Where(d => d.Product != null)
            .GroupBy(d => d.Product.Id)
            .ToDictionary(g => g.Key, g => g.ToArray());
        string NameOf(Guid id) => productById.TryGetValue(id, out var p) ? p.Name : ownDeals[id][0].Product.Name;

        foreach (var id in ownDeals.Keys.Union(values.ByProduct.Keys).OrderBy(NameOf).ToArray())
        {

            var label = s.ChildrenByRoot.ContainsKey(id)
                ? Texts.Format(App.Translations.Kpi.ProductUnassigned, NameOf(id))
                : NameOf(id);
            rows.Add(BuildSegment(label, SegmentKind.Product, ownDeals.TryGetValue(id, out var own) ? own : new Deal[0], s, w, values.Of(id)));
        }

        var noProduct = s.Deals.Where(d => d.Product == null).ToArray();
        if (noProduct.Length > 0)
            rows.Add(BuildSegment(App.Translations.Kpi.NoProduct, SegmentKind.NoProduct, noProduct, s, w, values.NoProduct));

        foreach (var root in s.Products.Where(p => s.ChildrenByRoot.ContainsKey(p.Id)).OrderBy(p => p.Name))
        {
            var familyIds = Descendants(s.ChildrenByRoot, root.Id);
            familyIds.Add(root.Id);
            var familyDeals = s.Deals
                .Select(d => new { Deal = d, Product = d.Product })
                .Where(x => x.Product != null && familyIds.Contains(x.Product.Id))
                .Select(x => x.Deal)
                .ToArray();
            var familyValue = new Dictionary<Guid, decimal>();
            foreach (var member in familyIds.Where(values.ByProduct.ContainsKey))
                foreach (var part in values.ByProduct[member])
                    familyValue[part.Key] = familyValue.TryGetValue(part.Key, out var sum) ? sum + part.Value : part.Value;
            if (familyDeals.Length > 0 || familyValue.Count > 0)
                rows.Add(BuildSegment(Texts.Format(App.Translations.Kpi.FamilyTotal, root.Name), SegmentKind.ProductFamily, familyDeals, s, w, familyValue));
        }

        return rows;
    }

    private static List<KpiSegment> BuildOwnerSegments(Source s, KpiWindow w)
    {
        var rows = new List<KpiSegment>();

        var byOwner = s.Deals
            .Select(d => new { Deal = d, Owner = d.Owner })
            .ToArray();

        foreach (var g in byOwner.Where(x => x.Owner != null)
                                 .GroupBy(x => x.Owner.Id)
                                 .OrderBy(g => g.First().Owner.Name))
        {
            var name = g.First().Owner.Name;
            var row = BuildSegment(string.IsNullOrWhiteSpace(name) ? App.Translations.Kpi.UnnamedUser : name,
                SegmentKind.Owner, g.Select(x => x.Deal).ToArray(), s, w);
            row.OwnerId = g.Key;
            rows.Add(row);
        }

        var noOwner = byOwner.Where(x => x.Owner == null).Select(x => x.Deal).ToArray();
        if (noOwner.Length > 0)
            rows.Add(BuildSegment(App.Translations.Kpi.Unassigned, SegmentKind.Owner, noOwner, s, w));

        return rows;
    }

    private static KpiSegment BuildSegment(string label, SegmentKind kind, Deal[] deals, Source s, KpiWindow w,
        Dictionary<Guid, decimal> value = null)
    {
        var seg = new KpiSegment { Label = label, Kind = kind };

        if (value == null)
        {
            value = new Dictionary<Guid, decimal>();
            foreach (var d in deals)
                value[d.Id] = AnnualValue(d);
        }
        var ids = new HashSet<Guid>(deals.Select(d => d.Id));

        var paying = value.Where(x => x.Value != 0m && !ids.Contains(x.Key))
            .Select(x => s.DealById.TryGetValue(x.Key, out var d) ? d : null)
            .Where(d => d != null)
            .ToArray();

        var currencies = deals.Concat(paying).Select(CurrencyOf).Distinct().ToArray();
        seg.Currency = currencies.Length == 1 ? currencies[0] : "";

        foreach (var d in deals.Where(IsActive))
        {
            seg.DealsActive++;
            if (AnnualValue(d) <= 0m) seg.DealsWithoutValue++;

            var h = Health(d, DealActs(s, d), s.DealsWithDraft.Contains(d.Id));
            if (!h.HasNextStep) seg.DealsWithoutNextStep++;
            if (h.DaysSinceLastActivity >= StaleDaysRed) seg.DealsStale++;
        }

        foreach (var d in deals.Concat(paying).Where(IsActive))
            Add(seg.WeightedPipelineByCurrency, CurrencyOf(d), Weighted(d, value.TryGetValue(d.Id, out var part) ? part : 0m));

        var calls = deals.SelectMany(d => DealActs(s, d))
            .Where(a => IsCall(a)
                && a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI
                && a.DateCreated >= w.From && a.DateCreated <= w.To)
            .ToArray();
        seg.CallsDone = calls.Length;
        seg.CallsWithEvidence = calls.Count(a => Flag(s.Evidence, a.Id));
        seg.EvidenceShare = Share(seg.CallsWithEvidence, seg.CallsDone);

        seg.OffersIssued = s.Offers.Count(o =>
        {
            if (o.DateCreated < w.From || o.DateCreated > w.To) return false;
            var deal = o.Deal;
            return deal != null && ids.Contains(deal.Id);
        });

        var moves = s.StageLog.Where(x => ids.Contains(x.DealId) && x.At >= w.From && x.At <= w.To).ToArray();
        seg.StageMovesForward = moves.Count(x => IsStageMoveForward(x.From, x.To));
        seg.DealsWon = moves.Where(x => x.To == DealStage._7WON).Select(x => x.DealId).Distinct().Count();
        seg.DealsLost = moves.Where(x => IsDealLoss(x.From, x.To)).Select(x => x.DealId).Distinct().Count();
        seg.OfferWinShare = Share(seg.DealsWon, seg.OffersIssued);

        var wonIds = moves.Where(x => x.To == DealStage._7WON).Select(x => x.DealId).ToList();
        if (paying.Length > 0)
        {
            var payingIds = new HashSet<Guid>(paying.Select(d => d.Id));
            wonIds.AddRange(s.StageLog
                .Where(x => x.To == DealStage._7WON && x.At >= w.From && x.At <= w.To && payingIds.Contains(x.DealId))
                .Select(x => x.DealId));
        }
        foreach (var id in wonIds.Distinct())
        {
            if (s.DealById.ContainsKey(id) && value.TryGetValue(id, out var part))
                seg.WonValue += part;
        }

        return seg;
    }

    private static void FillWeek(KpiModel m, Source s)
    {
        var f = s.Filter;

        var planned = (s.AllActivities ?? new Act[0])
            .Where(a => (m.PickedWeek ? a.ActivityState != ActivityState.CANCEL : AiOwnership.IsOpen(a.ActivityState)) && a.PlannedTo.HasValue
                        && a.PlannedTo.Value >= m.NextWeekFrom && a.PlannedTo.Value <= m.NextWeekTo)
            .Where(a => PlannedInScope(a, s))
            .OrderBy(a => a.PlannedTo.Value)
            .ToList();

        var ids = planned.Select(a => a.Id).ToList();
        var entities = ids.Count == 0
            ? new Dictionary<Guid, Activity>()
            : s.Db.ActivitySet.Where(a => ids.Contains(a.Id)).ToDictionary(a => a.Id);
        m.NextWeekPlan = planned
            .Select(a => entities.TryGetValue(a.Id, out var e) ? e : null)
            .Where(e => e != null)
            .ToList();

        var byPerson = planned
            .Where(a => a.AssignedToId.HasValue)
            .GroupBy(a => a.AssignedToId.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        foreach (var row in m.Owners.Where(o => o.OwnerId.HasValue))
            row.PlannedNextWeek = byPerson.TryGetValue(row.OwnerId.Value, out var n) ? n : 0;

        var week = s.StageLog.Where(x => x.At >= m.LastWeekFrom && x.At <= m.LastWeekTo).ToArray();
        m.LastWeekWon = DealsOf(s, week.Where(x => x.To == DealStage._7WON));
        m.LastWeekLost = DealsOf(s, week.Where(x => IsDealLoss(x.From, x.To)));

        var firstWinOfCompany = FirstWinOfCompany(s);
        foreach (var d in m.LastWeekWon)
        {
            var company = d.Company;
            if (company != null && firstWinOfCompany.TryGetValue(company.Id, out var first) && IsNewCustomer(first, m.LastWeekFrom))
                m.NewCustomerDeals.Add(d.Id);
        }
    }

    public static bool IsNewCustomer(DateTime firstWin, DateTime weekFrom) => firstWin >= weekFrom;

    private static void FillLosses(KpiModel m, Source s)
    {
        var w = m.Period;
        foreach (var x in s.StageLog.Where(x => IsDealLoss(x.From, x.To) && x.At >= w.From && x.At <= w.To))
            if (!m.LostAt.TryGetValue(x.DealId, out var at) || x.At > at)
                m.LostAt[x.DealId] = x.At;
        m.LostInPeriod = m.LostAt
            .OrderByDescending(kv => kv.Value)
            .Select(kv => s.DealById.TryGetValue(kv.Key, out var d) ? d : null)
            .Where(d => d != null)
            .ToList();
    }

    private static void FillWins(KpiModel m, Source s)
    {
        var w = m.Period;
        var last = new Dictionary<Guid, DateTime>();
        foreach (var x in s.StageLog.Where(x => x.To == DealStage._7WON && x.At >= w.From && x.At <= w.To))
            if (!last.TryGetValue(x.DealId, out var at) || x.At > at)
                last[x.DealId] = x.At;
        var companies = new HashSet<Guid>();
        foreach (var kv in last.OrderBy(kv => kv.Value))
        {
            if (!s.DealById.TryGetValue(kv.Key, out var d)) continue;
            m.WonInPeriod.Add(new WonDeal { DealId = d.Id, At = kv.Value, Currency = CurrencyOf(d), Value = AnnualValue(d) });
            if (d.Company != null) companies.Add(d.Company.Id);
        }
        var firstWin = FirstWinOfCompany(s);
        m.NewCustomersInPeriod = companies.Count(id => firstWin.TryGetValue(id, out var first) && first >= w.From && first <= w.To);
    }

    private static Dictionary<Guid, DateTime> FirstWinOfCompany(Source s)
    {
        var result = new Dictionary<Guid, DateTime>();
        foreach (var d in s.TenantDeals ?? new Deal[0])
        {
            DateTime at;
            if (s.FirstWonAt.TryGetValue(d.Id, out var logged)) at = logged;
            else if (d.DealStage == DealStage._7WON) at = DateTime.MinValue;
            else continue;
            var company = d.Company;
            if (company == null) continue;
            if (!result.TryGetValue(company.Id, out var known) || at < known)
                result[company.Id] = at;
        }
        return result;
    }

    private static void FillConversion(KpiModel m, Source s)
    {
        m.ConversionFrom = s.Now.Date.AddMonths(-ConversionMonths);
        var moves = s.StageLog.Select(x => new ConversionMove(x.DealId, x.At, Rank(x.To), x.To == DealStage._9LOST, x.To == DealStage._7WON, x.To?.Code ?? "")).ToList();
        foreach (var stage in LadderStages)
        {
            var row = ConversionOf(moves, stage.Code, Rank(stage), m.ConversionFrom, s.Now);
            var here = s.Deals.Where(d => d.DealStage == stage).ToArray();
            row.Stage = s.Filter.Product != null
                ? StageNames.For(s.Filter.Product, stage)
                : StageNames.ColumnText(stage.Name, here.Select(d => StageNames.For(d.Product, stage)));
            m.Conversion.Add(row);
        }
    }

    public readonly struct ConversionMove
    {
        public readonly Guid DealId;
        public readonly DateTime At;
        public readonly int Rank;
        public readonly bool ToLost, ToWon;
        public readonly string ToCode;
        public ConversionMove(Guid dealId, DateTime at, int rank, bool toLost, bool toWon, string toCode)
        {
            DealId = dealId; At = at; Rank = rank; ToLost = toLost; ToWon = toWon; ToCode = toCode;
        }
    }

    public static ConversionRow ConversionOf(IEnumerable<ConversionMove> moves, string stageCode, int rank, DateTime from, DateTime to)
    {
        var all = (moves ?? Enumerable.Empty<ConversionMove>()).ToList();
        var row = new ConversionRow { StageCode = stageCode };
        var entries = all.Where(x => x.ToCode == stageCode && x.At >= from && x.At <= to)
            .GroupBy(x => x.DealId).Select(g => g.OrderBy(x => x.At).First()).ToList();
        row.Entered = entries.Count;
        var byDeal = all.GroupBy(x => x.DealId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var e in entries)
        {
            var later = byDeal[e.DealId].Where(x => x.At > e.At).ToList();
            if (later.Any(x => x.ToLost)) row.Lost++;
            else if (later.Any(x => x.ToWon || x.Rank > rank)) row.MovedOn++;
            else row.Still++;
        }
        row.ConversionShare = Share(row.MovedOn, row.Entered);
        return row;
    }

    private static void FillPlanMonths(KpiModel m, Source s)
    {
        var year = s.Now.Year;
        var c = m.CompanyCurrency;
        var rows = (TargetSource == null ? Enumerable.Empty<TargetRow>() : TargetSource(s.Db) ?? Enumerable.Empty<TargetRow>())
            .Where(t => TargetInScope(s.Db, t, s.Filter, s.ProductScope))
            .Where(t => (string.IsNullOrWhiteSpace(t.Currency) ? NoCurrency : t.Currency) == c)
            .ToList();
        for (var month = 1; month <= 12; month++)
        {
            var from = new DateTime(year, month, 1);
            var to = from.AddMonths(1).AddTicks(-1);
            var live = rows.Where(t => t.From <= to && t.To >= from).ToList();
            var pm = new PlanMonth { Month = from };
            if (live.Count > 0)
            {
                var tier = live.Max(Tier);
                pm.Plan = Math.Round(live.Where(t => Tier(t) == tier).Sum(t => SpreadOver(t, from, to)));
                pm.HasPlan = true;
            }
            foreach (var id in s.StageLog.Where(x => x.To == DealStage._7WON && x.At >= from && x.At <= to).Select(x => x.DealId).Distinct())
                if (s.DealById.TryGetValue(id, out var d) && CurrencyOf(d) == c)
                    pm.Won += AnnualValue(d);
            m.PlanMonths.Add(pm);
        }
    }

    public static decimal SpreadOver(TargetRow t, DateTime from, DateTime to)
    {
        var days = (decimal)Math.Max(1, Math.Round((t.To - t.From).TotalDays));
        var start = t.From > from ? t.From : from;
        var end = t.To < to ? t.To : to;
        if (end <= start) return 0m;
        var overlap = (decimal)Math.Round((end - start).TotalDays);
        return t.Amount * Math.Min(1m, overlap / days);
    }

    private static List<Deal> DealsOf(Source s, IEnumerable<StageMove> moves)
    {
        return moves.OrderByDescending(x => x.At)
            .Select(x => x.DealId)
            .Distinct()
            .Select(id => s.DealById.TryGetValue(id, out var d) ? d : null)
            .Where(d => d != null)
            .ToList();
    }

    private static bool PlannedInScope(Act a, Source s)
    {
        var f = s.Filter;
        var productScope = s.ProductScope;
        if (f.Owner != null && a.AssignedToId != f.Owner.Id)
            return false;
        if (productScope == null && f.Territory == null)
            return true;
        if (!a.DealId.HasValue)
            return false;
        var deal = DealOf(s, a.DealId.Value);
        if (deal == null)
            return false;
        if (productScope != null && (deal.Product == null || !productScope.Contains(deal.Product.Id)))
            return false;
        if (f.Territory != null && (deal.Territory == null || deal.Territory.Id != f.Territory.Id))
            return false;
        return true;
    }

    private static string CompanyCurrencyOf(Tenant tenant, Source s)
    {
        var code = tenant == null ? null : tenant.DefaultCurrency;
        return CompanyCurrency(code, (s.TenantDeals ?? new Deal[0]).Where(IsActive).Select(CurrencyOf));
    }

    public static string CompanyCurrency(string configured, IEnumerable<string> dealCurrencies)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim().ToUpperInvariant();
        var top = (dealCurrencies ?? Enumerable.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c) && c != NoCurrency)
            .GroupBy(c => c)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault();
        return top == null ? "" : top.Key;
    }

    public static List<KeyValuePair<string, decimal>> CompanyFirst(Dictionary<string, decimal> byCurrency, string company)
    {
        return (byCurrency ?? new Dictionary<string, decimal>())
            .OrderBy(x => x.Key == company ? 0 : x.Key == NoCurrency ? 2 : 1)
            .ThenByDescending(x => x.Value)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToList();
    }

    private static List<KpiForecast> BuildForecasts(Source s, KpiModel m)
    {
        var targets = PickTargets(s, PlanDate(m.Period, s.Now));
        var result = new List<KpiForecast>();

        var active = s.Deals.Where(IsActive).ToArray();
        var currencies = active.Select(CurrencyOf)
            .Concat(targets.Select(t => string.IsNullOrWhiteSpace(t.Currency) ? NoCurrency : t.Currency))
            .Distinct()
            .OrderBy(c => c == m.CompanyCurrency ? 0 : c == NoCurrency ? 2 : 1)
            .ThenBy(c => c)
            .ToArray();

        foreach (var currency in currencies)
        {
            var mine = active.Where(d => CurrencyOf(d) == currency).ToArray();
            var f = new KpiForecast
            {
                Currency = currency,
                DealsCounted = mine.Length,
                DealsWithoutValue = mine.Count(d => AnnualValue(d) <= 0m),
            };

            foreach (var d in mine)
            {
                var weighted = Weighted(d, AnnualValue(d));
                f.Weighted += weighted;
                if (d.DealStage == DealStage._6CONTRACT || d.DealStage == DealStage._5FOLLOWUP)
                    f.Commit += weighted;
                else if (d.DealStage == DealStage._4SALES || d.DealStage == DealStage._3TRIAL)
                    f.Probable += weighted;
                else
                    f.Early += weighted;
            }

            var mineTargets = targets
                .Where(t => (string.IsNullOrWhiteSpace(t.Currency) ? NoCurrency : t.Currency) == currency)
                .ToArray();
            if (mineTargets.Length > 0)
            {
                f.HasTarget = true;
                f.Target = mineTargets.Sum(t => t.Amount);
                f.TargetFrom = mineTargets.Min(t => t.From);
                f.TargetTo = mineTargets.Max(t => t.To);
            }
            else
            {

                f.TargetFrom = m.Period.From;
                f.TargetTo = m.Period.To;
            }

            foreach (var id in s.StageLog
                .Where(x => x.To == DealStage._7WON && x.At >= f.TargetFrom && x.At <= f.TargetTo)
                .Select(x => x.DealId)
                .Distinct())
            {
                Deal d;
                if (s.DealById.TryGetValue(id, out d) && CurrencyOf(d) == currency)
                    f.Won += AnnualValue(d);
            }

            result.Add(f);
        }

        return result;
    }

    private static TargetRow[] PickTargets(Source s, DateTime at)
    {
        var source = TargetSource;
        if (source == null)
            return new TargetRow[0];

        var rows = source(s.Db) ?? Enumerable.Empty<TargetRow>();
        var live = rows
            .Where(t => t.From <= at && at <= t.To)
            .Where(t => TargetInScope(s.Db, t, s.Filter, s.ProductScope))
            .ToArray();
        if (live.Length == 0)
            return live;

        var bestTier = live.Max(Tier);
        return live.Where(t => Tier(t) == bestTier).ToArray();
    }

    public static DateTime PlanDate(KpiWindow period, DateTime now)
    {
        if (now < period.From) return period.From;
        if (now > period.To) return period.To;
        return now;
    }

    private static int Tier(TargetRow t)
    {
        return (t.ProductId.HasValue ? 1 : 0) + (t.OwnerId.HasValue ? 2 : 0);
    }

    private static bool TargetInScope(AppDatabase db, TargetRow t, KpiFilter filter, HashSet<Guid> productScope)
    {
        if (filter.Tenant != null && t.TenantId != filter.Tenant.Id)
            return false;
        if (productScope != null && t.ProductId.HasValue && !productScope.Contains(t.ProductId.Value))
            return false;
        if (filter.Owner != null && t.OwnerId.HasValue && t.OwnerId.Value != filter.Owner.Id)
            return false;
        return true;
    }

    internal static DealHealth Health(Deal d, Act[] dealActivities, bool hasDraft = false)
    {
        var h = new DealHealth { Deal = d };
        var live = (dealActivities ?? new Act[0]).Where(a => a.ActivityState != ActivityState.CANCEL).ToArray();

        h.HasNextStep = hasDraft || live.Any(a => AiOwnership.IsOpen(a.ActivityState));
        h.StayCount = live.Count(a => a.ActivityState == ActivityState.STAY);

        var last = live.Any() ? live.Max(a => a.DateCreated) : d.DateCreated;
        h.DaysSinceLastActivity = (int)Math.Floor((DateTime.Now - last).TotalDays);

        if (!h.HasNextStep) h.Reasons.Add(App.Translations.Activities.QueueNoNextStep);
        if (h.DaysSinceLastActivity >= StaleDaysRed) h.Reasons.Add(Texts.Format(App.Translations.Reporting.DaysWithoutActivity, h.DaysSinceLastActivity));
        else if (h.DaysSinceLastActivity >= StaleDaysAmber) h.Reasons.Add(Texts.Format(App.Translations.Reporting.DaysWithoutActivity, h.DaysSinceLastActivity));
        if (h.StayCount > MaxStayRepeats) h.Reasons.Add(Texts.Format(App.Translations.Reporting.RepeatedWithoutProgress, h.StayCount));

        bool red = !h.HasNextStep || h.DaysSinceLastActivity >= StaleDaysRed || h.StayCount > MaxStayRepeats;
        bool amber = h.DaysSinceLastActivity >= StaleDaysAmber || h.StayCount == MaxStayRepeats;
        h.Color = red ? "red" : (amber ? "amber" : "green");
        return h;
    }

    private static bool IsActive(Deal d)
    {
        return d.DealStage != null && !FinalStages.Contains(d.DealStage) && d.DealStage != DealStage._0NONE && d.QualifiedAt != null;
    }

    private static bool IsCall(Act a)
    {
        return a.IsCall;
    }

    private static bool IsOnScopedDeal(Act a, Source s)
    {
        return a.DealId.HasValue && s.DealById.ContainsKey(a.DealId.Value);
    }

    private static Deal DealOf(Source s, Guid id)
    {
        if (s.TenantDealById == null)
            s.TenantDealById = (s.TenantDeals ?? new Deal[0]).ToDictionary(d => d.Id);
        if (!s.TenantDealById.TryGetValue(id, out var deal))
        {
            deal = s.Db.DealSet.Include(d => d.Product).Include(d => d.Territory).FirstOrDefault(d => d.Id == id);
            s.TenantDealById[id] = deal;
        }
        return deal;
    }

    private static bool IsOnScopedDeal(GeneratedDocument o, Source s)
    {
        var deal = o.Deal;
        return deal != null && s.DealById.ContainsKey(deal.Id);
    }

    private static Act[] DealActs(Source s, Deal d)
    {
        Act[] found;
        return s.ActsByDeal.TryGetValue(d.Id, out found) ? found : new Act[0];
    }

    private static HashSet<Guid> ProductScope(KpiFilter filter, Dictionary<Guid, Product[]> childrenByRoot)
    {
        if (filter.Product == null)
            return null;

        var ids = new HashSet<Guid> { filter.Product.Id };
        if (filter.IncludeProductFamily)
            ids.UnionWith(Descendants(childrenByRoot, filter.Product.Id));
        return ids;
    }

    private static HashSet<Guid> Descendants(Dictionary<Guid, Product[]> childrenByParent, Guid id)
    {
        var result = new HashSet<Guid>();
        var queue = new Queue<Guid>(new[] { id });
        while (queue.Count > 0)
        {
            if (!childrenByParent.TryGetValue(queue.Dequeue(), out var kids))
                continue;
            foreach (var kid in kids)
                if (result.Add(kid.Id))
                    queue.Enqueue(kid.Id);
        }
        return result;
    }

    private static bool InScope(Deal d, KpiFilter filter, HashSet<Guid> productScope)
    {
        if (productScope != null)
        {
            var p = d.Product;
            if (p == null || !productScope.Contains(p.Id))
                return false;
        }
        if (filter.Owner != null)
        {
            var o = d.Owner;
            if (o == null || o.Id != filter.Owner.Id)
                return false;
        }
        if (filter.Territory != null)
        {
            var t = d.Territory;
            if (t == null || t.Id != filter.Territory.Id)
                return false;
        }
        if (filter.DealKind != null)
        {
            var k = d.DealKind ?? DealKind.NEW_BUSINESS;
            if (k.Id != filter.DealKind.Id)
                return false;
        }
        else if (filter.DefaultToNewBusiness)
        {
            var k = d.DealKind;
            if (k != null && k.Id != DealKind.NEW_BUSINESS.Id)
                return false;
        }
        return true;
    }

    private static string CurrencyOf(Deal d)
    {
        var currency = ProductSettings.EffectiveCurrency(d.Product);
        return currency == null || string.IsNullOrWhiteSpace(currency.Code) ? NoCurrency : currency.Code;
    }

    private static string OwnerName(Deal d)
    {
        var owner = d.Owner;
        return owner == null || string.IsNullOrWhiteSpace(owner.Name) ? "" : owner.Name;
    }

    private static decimal AnnualValue(Deal d)
    {
        return d.Value;
    }

    private static decimal Weighted(Deal d, decimal value)
    {
        return value * (d.DealStage == null ? 0m : d.DealStage.Probability) / 100m;
    }

    internal static bool IsStageMoveForward(DealStage from, DealStage to)
        => Rank(to) >= 1 && from != DealStage._0NONE && (Rank(from) < 0 || Rank(to) > Rank(from));

    internal static bool IsStageMoveBackward(DealStage from, DealStage to)
        => Rank(to) >= 1 && Rank(from) >= 1 && Rank(to) < Rank(from);

    internal static bool IsDealLoss(DealStage from, DealStage to)
        => to == DealStage._9LOST && from != DealStage._0NONE;

    private static int Rank(DealStage s)
    {
        if (s == DealStage._0NONE) return 0;
        if (s == DealStage._1SCREENING) return 1;
        if (s == DealStage._2DEMO) return 2;
        if (s == DealStage._3TRIAL) return 3;
        if (s == DealStage._4SALES) return 4;
        if (s == DealStage._5FOLLOWUP) return 5;
        if (s == DealStage._6CONTRACT) return 6;
        if (s == DealStage._7WON) return 7;
        return -1;
    }

    private static decimal Share(int part, int whole)
    {
        return whole <= 0 ? 0m : Math.Round(part * 100m / whole, 1);
    }

    private static void Add(Dictionary<string, decimal> into, string key, decimal value)
    {
        decimal current;
        into[key] = into.TryGetValue(key, out current) ? current + value : value;
    }

    private static bool Flag(Dictionary<Guid, bool> memo, Guid id)
    {
        bool value;
        return memo.TryGetValue(id, out value) && value;
    }

    private static int Median(List<int> values)
    {
        if (values == null || values.Count == 0) return 0;
        var sorted = values.OrderBy(x => x).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static DateTime Later(DateTime a, DateTime b)
    {
        return a >= b ? a : b;
    }
}
