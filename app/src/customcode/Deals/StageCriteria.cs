namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

public static class StageCriteria
{
    private const int MaxTreeDepth = 8;

    internal const int MaxEvidenceChars = 120000;

    private static IQueryable<T> OwnedBy<T>(AppDatabase db, Tenant tenant, IQueryable<T> set) where T : class, ITenantOwned
        => tenant == null ? set.Where(x => false) : Scope.OfTenant(db, tenant, set);

    internal const string ExtractionOutputContract =
        "OUTPUT FORMAT - return ONLY a JSON array, no other text, no code fences:\n"
        + "[{\"key\": \"criterion-key\", \"status\": \"evidenced\", \"value\": \"short factual value\", \"quote\": \"exact quote from the transcript or e-mail\"}]\n"
        + "Rules:\n"
        + "- Only include criteria keys from the list above that are actually mentioned in the text.\n"
        + "- Use status \"evidenced\" ONLY when the fact is clearly stated and backed by a verbatim quote.\n"
        + "- Use status \"partial\" when the fact is only hinted at, approximate, uncertain, or needs confirmation.\n"
        + "- NEVER invent facts or guess values. Omit criteria not mentioned in the text.\n"
        + "- Return [] when none of the listed criteria is mentioned.";

    public static string NormalizeKey(string text) => StepKeys.Normalize(text);

    public static string KeyOf(StageCriterion criterion)
    {
        if (criterion == null)
            return "";
        var own = NormalizeKey(criterion.Key);
        return own.Length > 0 ? own : NormalizeKey(criterion.Name);
    }

    public static bool IsDefaultKey(StageCriterion criterion)
    {
        var own = NormalizeKey(criterion?.Key);
        return own.Length == 0 || own == NormalizeKey(criterion?.Name);
    }

    public static bool StampKey(StageCriterion criterion)
    {
        if (criterion == null)
            return false;
        var typed = NormalizeKey(criterion.Key);
        var key = typed.Length > 0 ? typed : NormalizeKey(criterion.Name);
        if (criterion.Key != null && string.Equals(criterion.Key, key, StringComparison.Ordinal))
            return false;
        criterion.Key = key;
        return true;
    }

    public static bool IsOpenPipelineStage(DealStage stage)
        => stage != null
            && stage != DealStage._0NONE
            && stage != DealStage._7WON
            && stage != DealStage._9LOST
            && stage != DealStage._8MERGED;

    public static IEnumerable<DealStage> OpenStages()
        => DealStage.AllEntries.Where(s => IsOpenPipelineStage(s)).OrderBy(s => s.Code);

    public static List<StageCriterion> ResolveEffective(
        Product mainProduct,
        IEnumerable<Product> otherProducts,
        DealStage stage,
        IEnumerable<StageCriterion> allCriteria,
        Tenant ownerTenant = null)
    {
        var result = new List<StageCriterion>();
        if (stage == null || allCriteria == null)
            return result;

        var effectiveOwner = ownerTenant ?? mainProduct?.Tenant;
        var live = allCriteria
            .Where(c => c != null
                && !c.Archived
                && c.Product != null
                && c.DealStage != null
                && SameStage(c.DealStage, stage)
                && c.Tenant?.Id == effectiveOwner?.Id)
            .ToList();

        if (live.Count == 0)
            return result;

        var byProductId = live
            .GroupBy(c => c.Product.Id)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(c => c.Order)
                    .ThenBy(c => c.Name ?? "", StringComparer.OrdinalIgnoreCase)
                    .ThenBy(KeyOf, StringComparer.Ordinal)
                    .ToList());

        var byKey = new Dictionary<string, StageCriterion>(StringComparer.Ordinal);

        void CollectTree(Product product)
        {
            if (product == null)
                return;
            var seenProducts = new HashSet<Guid>();
            var depth = 0;
            for (var p = product; p != null && depth < MaxTreeDepth && seenProducts.Add(p.Id); p = p.ParentProduct, depth++)
            {
                if (!byProductId.TryGetValue(p.Id, out var ownCriteria))
                    continue;
                foreach (var c in ownCriteria)
                {
                    var key = KeyOf(c);
                    if (key.Length == 0)
                        continue;

                    if (!byKey.ContainsKey(key))
                        byKey[key] = c;
                }
            }
        }

        CollectTree(mainProduct);

        foreach (var other in (otherProducts ?? Enumerable.Empty<Product>()).Where(p => p != null))
            CollectTree(other);

        return byKey.Values
            .OrderBy(c => c.Order)
            .ThenBy(c => c.Name ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(KeyOf, StringComparer.Ordinal)
            .ToList();
    }

    private static bool SameStage(DealStage a, DealStage b)
        => a != null && b != null && (a.Id == b.Id || string.Equals(a.Code, b.Code, StringComparison.Ordinal));

    public static List<Product> AdditionalProductsOf(Deal deal, IEnumerable<DealItem> items = null)
    {
        if (deal == null)
            return new List<Product>();
        if (deal.Product != null)
            return DealSteps.OtherProcessProducts(deal, items);
        return (items ?? deal.DealItems ?? Enumerable.Empty<DealItem>()).Where(i => i != null).OrderBy(i => i.Order)
            .Select(SalesOrders.ProductOf).Where(p => p != null)
            .GroupBy(p => p.Id).Select(g => g.First()).ToList();
    }

    public static List<StageCriterion> EffectiveFor(AppDatabase db, Deal deal, DealStage stage = null)
        => EffectiveFor(db, deal, new[] { stage ?? deal?.DealStage }).ToList();

    private static List<StageCriterion> EffectiveFor(AppDatabase db, Deal deal, IEnumerable<DealStage> stages)
    {
        var result = new List<StageCriterion>();
        if (db == null || deal == null)
            return result;
        var wanted = stages.Where(IsOpenPipelineStage).ToList();
        if (wanted.Count == 0)
            return result;

        var owner = deal.Tenant;
        var live = OwnedBy(db, owner, db.StageCriterionSet).Where(c => !c.Archived).ToList();
        if (live.Count == 0)
            return result;

        var others = AdditionalProductsOf(deal, db.DealItemSet.Where(i => i.Deal == deal).ToList());
        foreach (var stage in wanted)
            result.AddRange(ResolveEffective(deal.Product, others, stage, live, owner));
        return result;
    }

    public static List<StageCriterion> EffectiveForDeal(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null || !Scope.CanViewDeal(db, ctx, deal))
            return new List<StageCriterion>();
        return EffectiveFor(db, deal);
    }

    public sealed class Row
    {
        public StageCriterion Criterion;
        public string Key = "";
        public DealCriterion Record;
        public CriterionStatus Status;
        public CriterionSource Source;
        public string Value = "";
        public string Quote = "";
        public Activity Activity;
        public bool FromOtherProcess;
    }

    public sealed class Summary
    {
        public List<Row> Rows = new List<Row>();
        public int EvidencedCount;
        public int PartialCount;
        public int TotalCount;
        public List<Row> MissingRequired = new List<Row>();
        public decimal EvidenceRatio => ComputeEvidenceRatio(EvidencedCount, TotalCount);
    }

    public static decimal ComputeEvidenceRatio(int evidenced, int total)
    {
        if (total <= 0)
            return 1.0m;
        if (evidenced <= 0)
            return 0m;
        if (evidenced >= total)
            return 1.0m;
        return (decimal)evidenced / total;
    }

    public static decimal ForecastWithEvidence(decimal value, decimal probabilityPercent, int evidenced, int total)
        => value * (probabilityPercent / 100m) * ComputeEvidenceRatio(evidenced, total);

    public static Summary Evaluate(
        Deal deal,
        IEnumerable<StageCriterion> effectiveCriteria,
        IEnumerable<DealCriterion> dealCriteria)
    {
        var summary = new Summary();
        var effective = (effectiveCriteria ?? Enumerable.Empty<StageCriterion>()).Where(c => c != null).ToList();
        if (effective.Count == 0)
            return summary;

        var records = (dealCriteria ?? Enumerable.Empty<DealCriterion>()).Where(r => r != null).ToList();
        var byKey = new Dictionary<string, DealCriterion>(StringComparer.Ordinal);
        var byCriterionId = new Dictionary<Guid, DealCriterion>();

        foreach (var rec in records)
        {
            var key = NormalizeKey(rec.CriterionKey);
            if (key.Length == 0 && rec.StageCriterion != null)
                key = KeyOf(rec.StageCriterion);
            if (key.Length > 0 && (!byKey.TryGetValue(key, out var existing) || RecordRank(rec) > RecordRank(existing)))
                byKey[key] = rec;
            if (rec.StageCriterion != null && (!byCriterionId.TryGetValue(rec.StageCriterion.Id, out var existingById) || RecordRank(rec) > RecordRank(existingById)))
                byCriterionId[rec.StageCriterion.Id] = rec;
        }

        foreach (var criterion in effective)
        {
            var key = KeyOf(criterion);
            DealCriterion rec = null;
            if (key.Length > 0)
                byKey.TryGetValue(key, out rec);
            if (rec == null)
                byCriterionId.TryGetValue(criterion.Id, out rec);

            var status = rec?.Status ?? CriterionStatus.MISSING;
            var row = new Row
            {
                Criterion = criterion,
                Key = key,
                Record = rec,
                Status = status,
                Source = rec?.Source,
                Value = rec?.Value ?? "",
                Quote = rec?.Quote ?? "",
                Activity = rec?.Activity,
                FromOtherProcess = DealProductRule.IsOtherProcess(deal, criterion.Product),
            };
            summary.Rows.Add(row);
            summary.TotalCount++;
            if (status == CriterionStatus.EVIDENCED)
                summary.EvidencedCount++;
            else if (status == CriterionStatus.PARTIAL)
                summary.PartialCount++;

            if (criterion.Required && status != CriterionStatus.EVIDENCED)
                summary.MissingRequired.Add(row);
        }

        return summary;
    }

    private static int RecordRank(DealCriterion r)
    {
        var statusScore = r.Status == CriterionStatus.EVIDENCED ? 30
            : r.Status == CriterionStatus.PARTIAL ? 20
            : 10;
        var sourceScore = r.Source == CriterionSource.MANUAL ? 3
            : r.Source == CriterionSource.CALL ? 2
            : 1;
        return statusScore + sourceScore;
    }

    public static Summary SummaryFor(AppDatabase db, Deal deal, DealStage stage = null)
    {
        if (db == null || deal == null)
            return new Summary();
        var effective = EffectiveFor(db, deal, stage);
        if (effective.Count == 0)
            return new Summary();
        return Evaluate(deal, effective, RecordsOf(db, deal));
    }

    private static List<DealCriterion> RecordsOf(AppDatabase db, Deal deal)
        => OwnedBy(db, deal.Tenant, db.DealCriterionSet).Where(dc => dc.Deal == deal).ToList();

    public static Dictionary<Guid, Summary> SummariesFor(AppDatabase db, IEnumerable<Deal> deals)
    {
        var result = new Dictionary<Guid, Summary>();
        var open = (deals ?? Enumerable.Empty<Deal>()).Where(d => d != null && IsOpenPipelineStage(d.DealStage)).ToList();
        if (db == null || open.Count == 0)
            return result;

        DealStage won = DealStage._7WON, lost = DealStage._9LOST, merged = DealStage._8MERGED, none = DealStage._0NONE;

        foreach (var group in open.GroupBy(d => d.Tenant?.Id))
        {
            var owner = group.First().Tenant;
            var live = OwnedBy(db, owner, db.StageCriterionSet).Where(c => !c.Archived).ToList();
            if (live.Count == 0)
                continue;

            var ids = group.Select(d => d.Id).ToHashSet();
            var records = OwnedBy(db, owner, db.DealCriterionSet)
                .Where(r => r.Deal.DealStage != won && r.Deal.DealStage != lost && r.Deal.DealStage != merged && r.Deal.DealStage != none)
                .ToList().Where(r => ids.Contains(r.Deal.Id)).ToLookup(r => r.Deal.Id);
            var items = db.DealItemSet.Where(i => i.Deal.Tenant == owner)
                .Where(i => i.Deal.DealStage != won && i.Deal.DealStage != lost && i.Deal.DealStage != merged && i.Deal.DealStage != none)
                .ToList().Where(i => ids.Contains(i.Deal.Id)).ToLookup(i => i.Deal.Id);

            foreach (var deal in group)
            {
                var effective = ResolveEffective(deal.Product, AdditionalProductsOf(deal, items[deal.Id]), deal.DealStage, live, owner);
                if (effective.Count > 0)
                    result[deal.Id] = Evaluate(deal, effective, records[deal.Id]);
            }
        }
        return result;
    }

    public static Dictionary<Guid, decimal> EvidenceRatiosFor(AppDatabase db, IEnumerable<Deal> deals)
        => SummariesFor(db, deals).ToDictionary(x => x.Key, x => x.Value.EvidenceRatio);

    public static bool IsForwardMove(DealStage fromStage, DealStage toStage)
        => IsOpenPipelineStage(fromStage) && toStage != null
            && (toStage == DealStage._7WON || (IsOpenPipelineStage(toStage) && string.CompareOrdinal(toStage.Code, fromStage.Code) > 0));

    public static List<Row> MissingRequiredForMove(DealStage fromStage, DealStage toStage, Summary currentSummary)
        => IsForwardMove(fromStage, toStage) ? currentSummary?.MissingRequired ?? new List<Row>() : new List<Row>();

    public static bool MayMoveWithoutWarning(AppDatabase db, Deal deal, DealStage targetStage)
    {
        if (db == null || deal == null || !IsForwardMove(deal.DealStage, targetStage))
            return true;

        var board = BoardOf(db);
        var summary = board != null && board.Stages.TryGetValue(deal.Id, out var stageId) && stageId == deal.DealStage.Id
            ? board.Rows.GetValueOrDefault(deal.Id)
            : SummaryFor(db, deal, deal.DealStage);
        return MissingRequiredForMove(deal.DealStage, targetStage, summary).Count == 0;
    }

    public static string MissingRequiredWarning(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null || !IsOpenPipelineStage(deal.DealStage))
            return "";
        var summary = SummaryFor(db, deal);
        if (summary.MissingRequired.Count == 0)
            return "";
        var names = string.Join(", ", summary.MissingRequired.Select(r => r.Criterion.Name));
        return Texts.Format(App.Translations.Deals.CriteriaMissingRequiredWarning, names);
    }

    public static DealCriterion UpsertManual(
        AppDatabase db,
        Deal deal,
        StageCriterion stageCriterion,
        CriterionStatus status,
        string value,
        string quote)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (deal == null)
            throw new BusinessException(App.Translations.Deals.CriteriaDealRequired);
        if (DealSplitMerge.IsMerged(deal))
            throw new BusinessException(App.Translations.Deals.MergedDealLocked);
        if (stageCriterion == null)
            throw new BusinessException(App.Translations.Deals.CriteriaSelectCriterion);

        var key = KeyOf(stageCriterion);
        if (key.Length == 0)
            throw new BusinessException(App.Translations.Deals.CriteriaSelectCriterion);

        var same = RecordsOf(db, deal)
            .Where(dc => NormalizeKey(dc.CriterionKey) == key || dc.StageCriterion?.Id == stageCriterion.Id)
            .OrderByDescending(RecordRank).ToList();

        foreach (var extra in same.Skip(1))
            db.DealCriterionSet.Delete(extra);

        var record = same.FirstOrDefault() ?? db.DealCriterionSet.Add(new DealCriterion
        {
            Deal = deal,
            Tenant = deal.Tenant,
            CriterionKey = key,
            Value = "",
            Quote = "",
        });

        record.StageCriterion = stageCriterion;
        record.CriterionKey = key;
        record.Status = status ?? CriterionStatus.MISSING;
        record.Source = CriterionSource.MANUAL;
        record.Value = (value ?? "").Trim();
        record.Quote = (quote ?? "").Trim();
        record.Activity = null;

        db.SaveChanges();
        Boards.Remove(db);
        return record;
    }

    internal static void MergeDealCriteria(AppDatabase db, Deal source, Deal target)
    {
        if (db == null || source == null || target == null)
            return;
        var sourceRows = RecordsOf(db, source);
        if (sourceRows.Count == 0)
            return;
        foreach (var moved in MergeRecords(sourceRows, RecordsOf(db, target)))
            moved.Deal = target;
    }

    internal static void CopyCriteriaToSplit(AppDatabase db, Deal source, Deal split)
    {
        if (db == null || source == null || split == null)
            return;
        var rows = RecordsOf(db, source);
        if (rows.Count == 0)
            return;
        foreach (var (criterion, row) in RecordsFor(EffectiveFor(db, split, OpenStages()), rows))
            db.DealCriterionSet.Add(new DealCriterion
            {
                Deal = split,
                Tenant = split.Tenant,
                StageCriterion = criterion,
                CriterionKey = KeyOf(criterion),
                Status = row.Status,
                Source = row.Source,
                Value = row.Value ?? "",
                Quote = row.Quote ?? "",
                Activity = row.Activity,
            });
    }

    internal static List<(StageCriterion Criterion, DealCriterion Row)> RecordsFor(IEnumerable<StageCriterion> criteria, IEnumerable<DealCriterion> rows)
    {
        var byKey = rows.GroupBy(r => NormalizeKey(r.CriterionKey)).Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(RecordRank).First(), StringComparer.Ordinal);
        return criteria.GroupBy(KeyOf).Where(g => byKey.ContainsKey(g.Key)).Select(g => (g.First(), byKey[g.Key])).ToList();
    }

    internal static List<DealCriterion> MergeRecords(IEnumerable<DealCriterion> sourceRows, IEnumerable<DealCriterion> targetRows)
    {
        var moved = new List<DealCriterion>();
        var targetByKey = new Dictionary<string, DealCriterion>(StringComparer.Ordinal);
        foreach (var tr in targetRows)
        {
            var k = NormalizeKey(tr.CriterionKey);
            if (k.Length > 0 && (!targetByKey.TryGetValue(k, out var known) || RecordRank(tr) > RecordRank(known)))
                targetByKey[k] = tr;
        }
        foreach (var sr in sourceRows)
        {
            var k = NormalizeKey(sr.CriterionKey);
            if (k.Length == 0 || !targetByKey.TryGetValue(k, out var existing))
            {
                moved.Add(sr);
                if (k.Length > 0) targetByKey[k] = sr;
                continue;
            }
            if (existing.Source == CriterionSource.MANUAL && existing.Status != CriterionStatus.MISSING)
                continue;
            if (RecordRank(sr) > RecordRank(existing))
            {
                existing.Status = sr.Status;
                existing.Source = sr.Source;
                existing.Value = sr.Value ?? "";
                existing.Quote = sr.Quote ?? "";
                existing.Activity = sr.Activity;
                if (existing.StageCriterion == null)
                    existing.StageCriterion = sr.StageCriterion;
            }
        }
        return moved;
    }

    public sealed class ExtractedItem
    {
        public string Key = "";
        public CriterionStatus Status;
        public string Value = "";
        public string Quote = "";
    }

    public static List<ExtractedItem> ParseExtractionJson(string raw)
    {
        var result = new List<ExtractedItem>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var stripped = AiService.StripCodeFences(raw).Trim();
        var jsonText = ExtractJsonPayload(stripped);
        if (string.IsNullOrEmpty(jsonText))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                array = doc.RootElement;
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && (TryGetPropertyIgnoreCase(doc.RootElement, "criteria", out array)
                    || TryGetPropertyIgnoreCase(doc.RootElement, "items", out array))
                && array.ValueKind == JsonValueKind.Array)
            {

            }
            else
                return result;

            foreach (var elem in array.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;
                var key = NormalizeKey(ReadString(elem, "key"));
                if (key.Length == 0)
                    continue;

                var statusRaw = ReadString(elem, "status").Trim().ToLowerInvariant();
                CriterionStatus status;
                if (statusRaw == "evidenced")
                    status = CriterionStatus.EVIDENCED;
                else if (statusRaw == "partial")
                    status = CriterionStatus.PARTIAL;
                else
                    continue;

                var value = ReadString(elem, "value").Trim();
                var quote = ReadString(elem, "quote").Trim();

                if (value.Length == 0 && quote.Length == 0)
                    continue;

                if (quote.Length == 0)
                    status = CriterionStatus.PARTIAL;

                var uncertain = ReadBool(elem, "uncertain");
                var confidence = ReadString(elem, "confidence").Trim().ToLowerInvariant();
                if (status == CriterionStatus.EVIDENCED && (uncertain || confidence == "low" || confidence == "uncertain"))
                    status = CriterionStatus.PARTIAL;

                result.Add(new ExtractedItem
                {
                    Key = key,
                    Status = status,
                    Value = value,
                    Quote = quote,
                });
            }
        }
        catch (JsonException ex)
        {
            App.Log.Warning($"StageCriteria.ParseExtractionJson: invalid JSON ({ex.Message}).");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"StageCriteria.ParseExtractionJson: unexpected error ({ex.Message}).");
        }
        return result;
    }

    private static string ExtractJsonPayload(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var arrStart = text.IndexOf('[');
        var arrEnd = text.LastIndexOf(']');
        var objStart = text.IndexOf('{');
        var objEnd = text.LastIndexOf('}');

        if (arrStart >= 0 && arrEnd > arrStart && (objStart < 0 || arrStart < objStart))
            return text.Substring(arrStart, arrEnd - arrStart + 1);
        if (objStart >= 0 && objEnd > objStart)
            return text.Substring(objStart, objEnd - objStart + 1);
        return "";
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var val))
            return "";
        return val.ValueKind == JsonValueKind.String ? (val.GetString() ?? "")
            : val.ValueKind == JsonValueKind.Number || val.ValueKind == JsonValueKind.True || val.ValueKind == JsonValueKind.False
                ? val.ToString()
                : "";
    }

    private static bool ReadBool(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var val))
            return false;
        if (val.ValueKind == JsonValueKind.True) return true;
        if (val.ValueKind == JsonValueKind.String && bool.TryParse(val.GetString(), out var parsed)) return parsed;
        return false;
    }

    private static string Letters(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in (text ?? "").Normalize(NormalizationForm.FormKC))
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    internal static List<ExtractedItem> CheckQuotes(IEnumerable<ExtractedItem> items, string evidenceText)
    {
        var letters = Letters(evidenceText);
        var result = new List<ExtractedItem>();
        foreach (var item in items ?? Enumerable.Empty<ExtractedItem>())
        {
            var quote = Letters(item.Quote);
            if (quote.Length >= 4 && letters.Contains(quote, StringComparison.Ordinal))
            {
                result.Add(item);
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.Value))
                continue;
            result.Add(new ExtractedItem { Key = item.Key, Status = CriterionStatus.PARTIAL, Value = item.Value, Quote = "" });
        }
        return result;
    }

    public static bool CanApplyExtraction(DealCriterion existing, CriterionStatus incomingStatus)
    {
        if (incomingStatus != CriterionStatus.PARTIAL && incomingStatus != CriterionStatus.EVIDENCED)
            return false;
        if (existing == null)
            return true;
        if (existing.Status == CriterionStatus.EVIDENCED)
            return false;
        if (existing.Source == CriterionSource.MANUAL && existing.Status != CriterionStatus.MISSING)
            return false;
        return true;
    }

    public static int ApplyExtracted(
        Deal deal,
        Activity activity,
        CriterionSource source,
        IEnumerable<StageCriterion> effectiveCriteria,
        IList<DealCriterion> existingRecords,
        IEnumerable<ExtractedItem> extracted,
        Func<DealCriterion> create)
    {
        if (deal == null || source == null || effectiveCriteria == null || extracted == null || create == null)
            return 0;

        var effectiveByKey = new Dictionary<string, StageCriterion>(StringComparer.Ordinal);
        foreach (var c in effectiveCriteria.Where(c => c != null && !c.Archived))
        {
            var k = KeyOf(c);
            if (k.Length > 0 && !effectiveByKey.ContainsKey(k))
                effectiveByKey[k] = c;
        }
        if (effectiveByKey.Count == 0)
            return 0;

        var records = existingRecords ?? new List<DealCriterion>();
        var byKey = new Dictionary<string, DealCriterion>(StringComparer.Ordinal);
        foreach (var r in records.Where(r => r != null))
        {
            var k = NormalizeKey(r.CriterionKey);
            if (k.Length == 0 && r.StageCriterion != null)
                k = KeyOf(r.StageCriterion);
            if (k.Length > 0 && (!byKey.TryGetValue(k, out var known) || RecordRank(r) > RecordRank(known)))
                byKey[k] = r;
        }

        var changed = 0;
        foreach (var item in extracted.Where(i => i != null))
        {
            var key = NormalizeKey(item.Key);
            if (key.Length == 0 || !effectiveByKey.TryGetValue(key, out var criterion))
                continue;

            byKey.TryGetValue(key, out var existing);
            if (!CanApplyExtraction(existing, item.Status))
                continue;

            if (existing != null
                && existing.Status == CriterionStatus.PARTIAL
                && item.Status == CriterionStatus.PARTIAL
                && !string.IsNullOrWhiteSpace(existing.Value)
                && (!string.IsNullOrWhiteSpace(existing.Quote) || string.IsNullOrWhiteSpace(item.Quote)))
                continue;

            var row = existing;
            if (row == null)
            {
                row = create();
                row.Deal = deal;
                row.CriterionKey = key;
                row.Value = "";
                row.Quote = "";
                byKey[key] = row;
            }

            row.StageCriterion = criterion;
            row.CriterionKey = key;
            row.Status = item.Status;
            row.Source = source;
            row.Value = item.Value ?? "";
            row.Quote = item.Quote ?? "";
            row.Activity = activity;
            changed++;
        }

        return changed;
    }

    internal static bool IsOpenForAi(Row row)
        => row != null && CanApplyExtraction(row.Record, CriterionStatus.PARTIAL);

    private static List<Row> OpenRowsForAi(AppDatabase db, Deal deal, out List<StageCriterion> effective)
    {
        effective = new List<StageCriterion>();
        if (deal == null || !IsOpenPipelineStage(deal.DealStage))
            return new List<Row>();
        effective = EffectiveFor(db, deal, OpenStages().OrderBy(s => SameStage(s, deal.DealStage) ? 0 : 1).ToList());
        if (effective.Count == 0)
            return new List<Row>();
        var open = Evaluate(deal, effective, RecordsOf(db, deal)).Rows.Where(IsOpenForAi).ToList();
        return open.Any(r => SameStage(r.Criterion.DealStage, deal.DealStage))
            ? open.GroupBy(r => r.Key).Select(g => g.First()).ToList()
            : new List<Row>();
    }

    private static bool AiIsOn => AiGatewayClient.IsConfigured || AiService.RunOverride != null;

    internal static bool WantsExtraction(AppDatabase db, Deal deal)
    {
        try
        {
            if (db == null || deal == null)
                return false;
            using var tenant = EnterTenantOf(db, deal);
            return AiIsOn && OpenRowsForAi(db, deal, out _).Count > 0 && PromptFor(db, deal) != null;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"StageCriteria: whether deal '{deal?.Name}' has open criteria could not be read ({ex.Message}).");
            return false;
        }
    }

    private static PromptSetting PromptFor(AppDatabase db, Deal deal)
        => PromptLookup.Resolve(db, DefaultPromptFor.STAGE_CRITERIA, deal.Product);

    private static IDisposable EnterTenantOf(AppDatabase db, Deal deal)
        => TenantRun.Enter(deal.Tenant);

    internal static int ExtractFromActivity(AppDatabase db, Activity activity, CriterionSource source, string evidenceText)
    {
        var deal = activity?.Deal;
        if (db == null || deal == null || source == null || string.IsNullOrWhiteSpace(evidenceText) || !AiIsOn)
            return 0;

        using var tenant = EnterTenantOf(db, deal);
        var openRows = OpenRowsForAi(db, deal, out var effective);
        if (openRows.Count == 0)
            return 0;
        var setting = PromptFor(db, deal);
        if (setting == null)
        {
            App.Log.Debug($"StageCriteria: no STAGE_CRITERIA prompt for deal '{deal.Name}' - the criteria are filled by hand.");
            return 0;
        }

        var evidence = evidenceText.Trim();
        if (evidence.Length > MaxEvidenceChars)
            evidence = evidence.Substring(0, MaxEvidenceChars);
        string raw;
        using (AiCostLedger.For(activity: activity, deal: deal, label: setting.Name))
            raw = ActivityAi.RunPrompt(db, setting, BuildExtractionInput(deal, source, openRows, evidence), ExtractionOutputContract, "stage criteria");

        var found = CheckQuotes(ParseExtractionJson(raw), evidence);
        if (found.Count == 0)
            return 0;

        var dealId = deal.Id;
        var now = db.DealSet.FirstOrDefault(d => d.Id == dealId);
        if (now == null || !IsOpenPipelineStage(now.DealStage))
            return 0;
        lock (DealSteps.GateOf(now))
        {
            var applied = ApplyExtracted(now, activity, source, effective, RecordsOf(db, now), found,

                () => db.DealCriterionSet.Add(new DealCriterion { Deal = now, Tenant = now.Tenant, CriterionKey = "", Value = "", Quote = "" }));
            if (applied > 0)
            {
                db.SaveChangesWithoutEventPropagation();
                App.Log.Info($"StageCriteria: deal '{now.Name}' ({source.Code}, '{activity.Name}'): {applied} criteria written.");
            }
            return applied;
        }
    }

    internal static int ReadIncomingEmail(AppDatabase db, Activity mail)
    {
        try
        {
            if (mail?.Deal == null || mail.Type != ActivityType.IncomingEmail || !WantsExtraction(db, mail.Deal))
                return 0;
            return ExtractFromActivity(db, mail, CriterionSource.EMAIL, MailText(mail.EmailSubject, mail.Description));
        }
        catch (Exception ex)
        {
            App.Log.Warning($"StageCriteria: the criteria could not be read from the e-mail '{mail?.Name}' ({ex.Message}).");
            return 0;
        }
    }

    internal static string MailText(string subject, string html)
    {
        var lines = ActivityEvidence.PlainText(HtmlUtils.UnwrapHtmlDocument(html ?? "")).ReplaceLineEndings("\n").Split('\n');
        var own = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (StartsHistory(line, i + 1 < lines.Length ? lines[i + 1].Trim() : ""))
                break;
            own.Add(line);
        }
        var text = string.Join("\n", own).Trim();
        return text.Length == 0 ? "" : ((subject ?? "").Trim() + "\n\n" + text).Trim();
    }

    private const System.Text.RegularExpressions.RegexOptions HistoryOptions =
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant;

    private static readonly System.Text.RegularExpressions.Regex HistoryLine = new System.Text.RegularExpressions.Regex(
        @"^(>|_{10,}|-{2,}\s*(original message|p[uů]vodn[ií] (zpr[aá]va|e-?mail)|forwarded message|p[rř]eposlan[aá] zpr[aá]va)|(on|am) .{6,200}(wrote|schrieb.{0,120}):$|(dne|po|[uú]t|st|[cč]t|p[aá]|so|ne) .{6,200}napsal(\(a\)|a|/a)?:$)",
        HistoryOptions);

    private static readonly System.Text.RegularExpressions.Regex HistoryFrom = new System.Text.RegularExpressions.Regex(
        @"^(from|od|von):\s*\S", HistoryOptions);

    private static readonly System.Text.RegularExpressions.Regex HistoryHeader = new System.Text.RegularExpressions.Regex(
        @"\b(sent|to|date|odesl[aá]no|komu|datum|gesendet|an):", HistoryOptions);

    private static bool StartsHistory(string line, string next)
        => HistoryLine.IsMatch(line)
            || (HistoryFrom.IsMatch(line) && (HistoryHeader.IsMatch(line) || HistoryHeader.IsMatch(next)));

    internal static string BuildExtractionInput(Deal deal, CriterionSource source, IEnumerable<Row> openRows, string evidenceText)
    {
        var sb = new StringBuilder();
        sb.Append("Deal: ").Append(deal?.Name ?? "").Append('\n');
        sb.Append("Stage: ").Append(deal?.DealStage?.Code ?? "").Append('\n');
        sb.Append("Source: ").Append(source?.Code ?? "").Append("\n\n");
        sb.Append("Criteria to evaluate (key | what we need to know | script question | current status):\n");
        foreach (var r in openRows ?? Enumerable.Empty<Row>())
        {
            sb.Append("- ").Append(r.Key)
              .Append(" | ").Append(r.Criterion?.Name ?? "")
              .Append(" | ").Append((r.Criterion?.Question ?? "").Replace("\r", "").Replace("\n", " "))
              .Append(" | current: ").Append(r.Status?.Code ?? "MISSING")
              .Append('\n');
        }
        sb.Append("\nEvidence text:\n").Append((evidenceText ?? "").Trim());
        return sb.ToString();
    }

    public static string ProgressText(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null || !IsOpenPipelineStage(deal.DealStage))
            return "";
        var summary = SummaryFor(db, deal);
        if (summary.TotalCount == 0)
            return "";
        return Texts.Format(App.Translations.Deals.CriteriaProgress, summary.EvidencedCount, summary.TotalCount);
    }

    public static bool HasCriteria(AppDatabase db, Deal deal)
        => db != null && deal != null && IsOpenPipelineStage(deal.DealStage) && EffectiveFor(db, deal).Count > 0;

    private sealed class Board
    {
        public DateTime At;
        public Dictionary<Guid, Summary> Rows;

        public Dictionary<Guid, Guid> Stages;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, Board> Boards = new();

    private static Board BoardOf(AppDatabase db)
        => Boards.TryGetValue(db, out var board) && board.At >= DateTime.Now.AddSeconds(-5) ? board : null;

    private static Summary OnBoard(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        var board = BoardOf(db);
        if (board == null)
        {
            DealStage lost = DealStage._9LOST, merged = DealStage._8MERGED, none = DealStage._0NONE;
            var deals = Scope.Deals(db.DealSet, db, ctx).Where(d => d.DealStage != lost && d.DealStage != merged && d.DealStage != none)
                .Include(d => d.Product).ToList();
            board = new Board { At = DateTime.Now, Rows = SummariesFor(db, deals), Stages = deals.ToDictionary(d => d.Id, d => d.DealStage.Id) };
            Boards.AddOrUpdate(db, board);
        }
        return board.Rows.TryGetValue(deal.Id, out var summary) ? summary : null;
    }

    public static Kanban.Tag KanbanBadge(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null || !IsOpenPipelineStage(deal.DealStage))
            return null;
        var summary = OnBoard(db, ctx, deal);
        if (summary == null || summary.TotalCount == 0)
            return null;
        var label = $"{App.Translations.Deals.CriteriaTag} {summary.EvidencedCount}/{summary.TotalCount}";
        var style = summary.EvidencedCount >= summary.TotalCount
            ? Kanban.TagStyle.Success
            : summary.MissingRequired.Count > 0
                ? Kanban.TagStyle.Warning
                : Kanban.TagStyle.Info;
        return new Kanban.Tag(label, style);
    }

    private static DealCriterion FindRecord(AppDatabase db, Deal deal, StageCriterion criterion)
        => db == null || deal == null || criterion == null
            ? null
            : Evaluate(deal, new[] { criterion }, RecordsOf(db, deal)).Rows[0].Record;

    public static bool MayRecord(AppDatabase db, IBusinessContext ctx, Deal deal, StageCriterion criterion)
    {
        if (!Access.MayWrite(ctx, db) || !Scope.CanUse(db, ctx, deal, criterion))
            return false;
        if (deal == null)
            return true;
        if (!Scope.CanViewDeal(db, ctx, deal) || !IsOpenPipelineStage(deal.DealStage))
            return false;
        return criterion == null || EffectiveFor(db, deal).Any(c => c.Id == criterion.Id);
    }

    public static CriterionStatus StatusFor(AppDatabase db, Deal deal, StageCriterion criterion)
        => FindRecord(db, deal, criterion)?.Status ?? CriterionStatus.MISSING;

    public static string StatusLabelFor(AppDatabase db, Deal deal, StageCriterion criterion)
        => StatusFor(db, deal, criterion)?.Name ?? "";

    public static string SourceLabelFor(AppDatabase db, Deal deal, StageCriterion criterion)
        => FindRecord(db, deal, criterion)?.Source?.Name ?? "";

    public static string ValueFor(AppDatabase db, Deal deal, StageCriterion criterion)
        => FindRecord(db, deal, criterion)?.Value ?? "";

    public static string QuoteFor(AppDatabase db, Deal deal, StageCriterion criterion)
        => FindRecord(db, deal, criterion)?.Quote ?? "";

    public static Activity ActivityFor(AppDatabase db, IBusinessContext ctx, Deal deal, StageCriterion criterion)
    {
        var activity = FindRecord(db, deal, criterion)?.Activity;
        return activity != null && Scope.CanView(db, ctx, activity) ? activity : null;
    }

    public static bool IsEvidenced(AppDatabase db, Deal deal, StageCriterion criterion)
        => StatusFor(db, deal, criterion) == CriterionStatus.EVIDENCED;

    public static string CriterionTitle(AppDatabase db, IBusinessContext ctx, StageCriterion criterion)
        => criterion == null || !Scope.CanUse(db, ctx, criterion) ? App.Translations.Deals.CriteriaSelectCriterion : criterion.Name ?? "";

    public static string QuestionNote(AppDatabase db, IBusinessContext ctx, StageCriterion criterion)
    {
        return criterion == null || !Scope.CanUse(db, ctx, criterion) ? "" : (criterion.Question ?? "").Trim();
    }

    public static string CriteriaOutlineSection(IEnumerable<StageCriterionDto> criteria, Func<string, string> productNameOf)
    {
        var list = (criteria ?? Enumerable.Empty<StageCriterionDto>()).Where(c => c != null && c.Archived != true).ToList();
        if (list.Count == 0)
            return "";
        var sb = new StringBuilder("### Stage criteria\n");
        foreach (var c in list.OrderBy(c => c.DealStage ?? "", StringComparer.Ordinal).ThenBy(c => c.Order ?? 0).ThenBy(c => c.Name ?? "", StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("- criterion ").Append(c.Key).Append(' ').Append(c.Name)
              .Append(" [stage ").Append(c.DealStage ?? "-");
            if (c.Required == true) sb.Append(", required");
            var key = NormalizeKey(c.CriterionKey);
            if (key.Length == 0) key = NormalizeKey(c.Name);
            if (key.Length > 0) sb.Append(", key ").Append(key);
            sb.Append(']');
            var prod = productNameOf?.Invoke(c.ProductKey);
            if (!string.IsNullOrWhiteSpace(prod)) sb.Append(" (").Append(prod).Append(')');
            if (!string.IsNullOrWhiteSpace(c.Question)) sb.Append(" - ").Append(c.Question.Replace("\r", "").Replace("\n", " "));
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
