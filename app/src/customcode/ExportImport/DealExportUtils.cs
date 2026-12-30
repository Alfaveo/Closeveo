namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DealExportUtils
{

    public const int CurrentFormatVersion = 3;

    public static DealExportDto BuildExportForDeal(AppDatabase db, Guid dealId, bool includeTranscripts)
    {
        var deal = db.DealSet.FirstOrDefault(d => d.Id == dealId);
        if (deal == null)
            return null;

        return BuildExport(db, DealExportFilter.Empty, includeTranscripts, deal);
    }

    public static DealExportDto BuildExport(AppDatabase db, DealExportFilter filter,
        bool includeTranscripts, Deal onlyDeal = null)
    {
        filter ??= DealExportFilter.Empty;

        var deals = onlyDeal != null
            ? new List<Deal> { onlyDeal }
            : TenantMatch.Deals(db).AsEnumerable().Where(filter.MatchesDeal).ToList();

        var documentsByDeal = ExportedDocuments(db, filter, onlyDeal)
            .GroupBy(o => o.Deal.Id)
            .ToDictionary(g => g.Key, g => g.OrderBy(o => o.DateCreated).ThenBy(o => o.Id).ToList());

        int skippedCancelled = 0;
        var dealDtos = new List<DealDto>();

        var creators = TenantMatch.Users(db).ToList()
            .Where(u => u.Account != null)
            .GroupBy(u => u.Account.Id)
            .ToDictionary(g => g.Key, g => g.First().Name);
        string CreatedBy(Activity a) => CreatorName(a, creators);

        foreach (var deal in deals.OrderBy(d => d.DateCreated))
        {
            int cancelledHere = 0;
            var cancelled = new List<Activity>();
            var acts = (deal.Activities ?? Enumerable.Empty<Activity>())
                .Where(filter.MatchesActivity)
                .Where(a =>
                {
                    if (a.ActivityState == ActivityState.CANCEL) { cancelledHere++; cancelled.Add(a); return false; }
                    return true;
                })
                .OrderBy(a => a.PlannedTo ?? a.DateCreated)
                .ThenBy(a => a.DateCreated)
                .ToList();

            if (filter.HasActivityFilter && acts.Count == 0)
                continue;
            skippedCancelled += cancelledHere;

            var dealItems = (deal.DealItems ?? Enumerable.Empty<DealItem>())
                .OrderBy(i => i.Name)
                .ThenBy(i => i.Id)
                .ToList();

            documentsByDeal.TryGetValue(deal.Id, out var dealDocuments);

            dealDtos.Add(new DealDto
            {
                DealNumber = deal.DealNumber,
                Name = deal.Name,
                ProductFamily = ProductFamilyUtils.Root(deal.Product)?.Name,
                Product = deal.Product?.Name,
                PriceTier = deal.PriceTier?.Name,
                Currency = ProductSettings.CurrencyCode(deal.Product),
                CreatedFromDeal = deal.CreatedFromDeal?.DealNumber ?? deal.CreatedFromDeal?.Name,
                Stage = deal.DealStage?.Code,
                StageProbability = deal.DealStage?.Probability,
                Value = deal.Value,
                Probability = deal.Probability,
                Owner = deal.Owner?.Name,
                Company = deal.Company?.Name,
                Contact = ContactLabel(deal.Contact),
                ContactEmail = deal.Contact?.Email,

                Contacts = DealContacts.Of(deal).Where(c => deal.Contact == null || c.Id != deal.Contact.Id).Select(c => new DealContactDto
                {
                    Name = ContactLabel(c),
                    Email = NullIfEmpty(c.Email),
                    Phone = NullIfEmpty(c.Phone),
                    Role = NullIfEmpty(c.Role),
                }).ToList(),
                ExpectedClosure = deal.ExpectedClosure,
                ReasonForLossOrWin = deal.ReasonForLossOrWin,
                DateCreated = deal.DateCreated,
                Description = deal.Description,
                DealItems = dealItems.Select(i => new DealItemDto
                {
                    Name = i.Name,

                    PriceItemType = i.PriceItemType?.Code,
                    Price = i.Price,
                    From = RangeValue(i, i.From),
                    To = RangeValue(i, i.To),
                    Count = NullIfZero(i.Count),
                    Recurring = i.Recurring,
                    Optional = i.Optional,
                    AnnualValue = DealUtils.DealValueUtils.AnnualValue(i),
                    Description = NullIfEmpty(i.Description),
                    PriceTier = i.PriceTier?.Name,
                    SourcePriceItem = i.PriceItem?.Name,
                    Manual = i.PriceItem == null,
                }).ToList(),
                Documents = (dealDocuments ?? new List<GeneratedDocument>()).Select(o => new DocumentDto
                {
                    DocumentNumber = NullIfEmpty(o.DocumentNumber),
                    Name = NullIfEmpty(o.Name),
                    Product = o.Product?.Name,
                    Activity = SafeActivityName(o),
                    DateCreated = o.DateCreated,
                    Status = o.DocumentStatus?.Code,
                    Template = NullIfEmpty(o.DocumentTemplate?.Name),
                    Owner = NullIfEmpty(o.Owner?.Name),

                    SignatureDate = o.SignatureDate,
                    CustomerSignature = o.CustomerSignature != null && o.CustomerSignature.HasAnyRevision(),

                    PdfGenerated = o.PDF != null && o.PDF.HasAnyRevision(),

                    Body = NullIfEmpty(o.Body),
                    ConfigStamp = NullIfEmpty(o.ConfigStamp),
                }).ToList(),
                Activities = acts.Select(a => new ActivityDto
                {
                    Name = a.Name,
                    ConfigStamp = NullIfEmpty(a.ConfigStamp),

                    Description = NullIfEmpty(a.Description),
                    Key = a.Id.ToString("D"),
                    Source = a.Source?.Code,
                    CreatedBy = CreatedBy(a),
                    PreviousActivityKey = a.PreviousActivity != null && acts.Any(previous => previous.Id == a.PreviousActivity.Id)
                        ? a.PreviousActivity.Id.ToString("D") : null,
                    StepVisibility = a.StepVisibility?.Code,
                    EvidenceKind = StepRunner.IsAssessmentStep(a?.DefaultActivity) ? "ASSESSMENT" : null,
                    DefaultActivityName = a?.DefaultActivity?.Name,
                    Type = a.Type?.Code,
                    State = a.ActivityState?.Code,
                    QualifiedProduct = a.Product?.Name,
                    PriceTier = a.PriceTier?.Name,
                    DocumentNumber = NullIfEmpty(a.GeneratedDocument?.DocumentNumber),
                    WaitingForPreviousActivity = a.WaitingForPreviousActivity ? true : (bool?)null,
                    AiStart = a.AiStart,
                    AiStop = a.AiStop,

                    AiState = ActivityUtils.IsAiRunning(a) ? "running"
                            : ActivityUtils.IsAiStale(a) ? "stale"
                            : null,

                    DealStageAtCreation = a.DealStage?.Code,
                    PlannedTo = a.PlannedTo,
                    PlannedEnd = a.PlannedEnd,
                    Duration = a.Duration,
                    DateCreated = a.DateCreated,
                    AssignedTo = a.AssignedTo?.Name,
                    HasAudio = a.AudioRecording != null && a.AudioRecording.HasAnyRevision(),
                    MeetingId = NullIfEmpty(a.MeetingId),
                    VoipCallId = NullIfEmpty(a.VoipCallId),

                    EmailSent = a.EmailSentAt.HasValue,
                    EmailSentAt = a.EmailSentAt,
                    ErrorMessage = NullIfEmpty(a.ErrorMessage),

                    ApiPayload = NullIfEmpty(a.ApiPayload),
                    AudioTranscript = includeTranscripts ? NullIfEmpty(ActivityEvidence.CallEvidence(db, a)) : null,
                    ActivitySummary = NullIfEmpty(ActivityUtils.SummaryOf(db, a)),
                    Assesment = NullIfEmpty(ActivityEvidence.AssessmentOf(db, a)),
                }).ToList(),

                CancelledActivities = cancelled
                    .OrderBy(a => a.DateCreated)
                    .Select(a => new CancelledActivityDto
                    {
                        Key = a.Id.ToString("D"),
                        Name = a.Name,
                        DefaultActivityName = a.DefaultActivity?.Name,
                        Type = a.Type?.Code,
                        DateCreated = a.DateCreated,
                        PlannedTo = a.PlannedTo,
                        PreviousActivityKey = a.PreviousActivity?.Id.ToString("D"),
                        PreviousDefaultActivityName = a.PreviousActivity?.DefaultActivity?.Name,
                        PreviousState = a.PreviousActivity?.ActivityState?.Code,
                        Source = a.Source?.Code,
                        CreatedBy = CreatedBy(a),
                    }).ToList(),
            });
        }

        return new DealExportDto
        {

            FormatVersion = CurrentFormatVersion,
            ExportedAt = DateTimeOffset.Now,
            Product = filter.ProductLabel,
            From = filter.After,
            To = filter.Before,
            ActivityTypes = filter.ActivityTypeCodes,
            IncludeTranscripts = includeTranscripts,
            DealCount = dealDtos.Count,
            ActivityCount = dealDtos.Sum(d => d.Activities.Count),
            DocumentCount = dealDtos.Sum(d => d.Documents.Count),
            SkippedCancelledActivities = skippedCancelled,
            Deals = dealDtos,
        };
    }

    internal static string CreatorName(Activity a, IReadOnlyDictionary<Guid, string> creators)
    {
        var account = a?.UserCreated;

        if (account == null || account.Id == Guid.Empty)
            return "system";

        if (IsTechnical(account))
            return "system";
        return creators != null && creators.TryGetValue(account.Id, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name

            : !string.IsNullOrWhiteSpace(SafeAccountName(account)) ? SafeAccountName(account) : "user " + account.Id.ToString("D").Substring(0, 8);
    }

    private static bool IsTechnical(Jetveo.Runtime.Api.Data.BusinessUser account)
    {
        try { return account.Type == Jetveo.Runtime.Api.Data.BusinessUserType.TechnicalUser; }
        catch (Exception) { return false; }
    }

    private static string SafeAccountName(Jetveo.Runtime.Api.Data.BusinessUser account)
    {
        try { return account?.Name ?? account?.Login; }
        catch (Exception) { return null; }
    }

    private static string ContactLabel(Contact c)
    {
        if (c == null) return null;
        var label = $"{c.Name ?? ""} {c.Surname ?? ""}".Trim();
        return string.IsNullOrWhiteSpace(label) ? null : label;
    }

    private static string NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static decimal? NullIfZero(decimal value) => value == 0m ? (decimal?)null : value;

    private static long? NullIfZero(long value) => value == 0 ? (long?)null : value;

    private static decimal? RangeValue(DealItem item, decimal value)
        => item?.PriceItemType == PriceItemType.BAND ? value : NullIfZero(value);

    private static string SafeActivityName(GeneratedDocument document) => document?.Activity?.Name;

    internal static string PlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        const System.Text.RegularExpressions.RegexOptions opts =
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline;

        var text = System.Text.RegularExpressions.Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", " ", opts);

        text = System.Text.RegularExpressions.Regex.Replace(text, @"<br\s*/?>|</(p|div|tr|li|h[1-6]|section|article|dt|dd)\s*>", "\n", opts);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"<[^>]+>", " ", opts);
        text = System.Net.WebUtility.HtmlDecode(text);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[ \t]+", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @" *\n *", "\n");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n");

        return NullIfEmpty(text.Trim());
    }

    public static string SerializeToYaml(DealExportDto export)
    {
        var serializer = new YamlDotNet.Serialization.SerializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.CamelCaseNamingConvention.Instance)
            .Build();

        return serializer.Serialize(export);
    }

    public static byte[] BuildExportFileContent(AppDatabase db, DealExportFilter filter,
        bool includeTranscripts, out DealExportDto export)
    {
        export = BuildExport(db, filter, includeTranscripts);
        return System.Text.Encoding.UTF8.GetBytes(SerializeToYaml(export));
    }

    public static IQueryable<Activity> PreviewActivities(bool show, IQueryable<Deal> deals, DateTime? after, DateTime? before,
        ICollection<ActivityType> activityTypes, ICollection<Product> products)
    {
        if (!show) return Enumerable.Empty<Activity>().AsQueryable();
        var filter = DealExportFilter.Of(after, before, activityTypes, products);

        return PreviewDeals(deals.Include(d => d.Activities).AsSplitQuery(), filter)
            .SelectMany(deal => ExportedActivities(deal, filter))
            .ToList()
            .AsQueryable();
    }

    private static List<Deal> PreviewDeals(IQueryable<Deal> deals, DealExportFilter filter)
        => deals.AsEnumerable().Where(filter.MatchesDeal).OrderBy(d => d.DateCreated).ToList();

    private static IEnumerable<Activity> ExportedActivities(Deal deal, DealExportFilter filter)
        => (deal.Activities ?? Enumerable.Empty<Activity>())
            .Where(a => a.ActivityState != ActivityState.CANCEL && filter.MatchesActivity(a))
            .OrderBy(a => a.PlannedTo ?? a.DateCreated)
            .ThenBy(a => a.DateCreated);

    private static IEnumerable<GeneratedDocument> ExportedDocuments(AppDatabase db, DealExportFilter filter,
        Deal onlyDeal = null)
        => db.GeneratedDocumentSet.AsEnumerable()
            .Where(o => o.Deal != null && (onlyDeal == null || o.Deal.Id == onlyDeal.Id))
            .Where(o => o.Activity == null || o.Activity.ActivityState != ActivityState.CANCEL)
            .Where(filter.MatchesDocument);
}

public sealed class DealExportFilter
{
    public static readonly DealExportFilter Empty = new DealExportFilter();

    public DateTime? After { get; private set; }
    public DateTime? Before { get; private set; }
    public IReadOnlyList<Product> Products { get; private set; } = Array.Empty<Product>();
    public IReadOnlyList<ActivityType> ActivityTypes { get; private set; } = Array.Empty<ActivityType>();

    public static DealExportFilter Of(DateTime? after, DateTime? before,
        IEnumerable<ActivityType> activityTypes, IEnumerable<Product> products)
        => new DealExportFilter
        {
            After = after?.Date,
            Before = before?.Date,
            ActivityTypes = (activityTypes ?? Enumerable.Empty<ActivityType>()).Where(t => t != null).ToList(),
            Products = (products ?? Enumerable.Empty<Product>()).Where(p => p != null).ToList(),
        };

    public bool HasProductFilter => Products.Count > 0;
    public bool HasActivityFilter => After.HasValue || Before.HasValue || ActivityTypes.Count > 0;
    public bool IsEmpty => !HasProductFilter && !HasActivityFilter;

    public bool MatchesDeal(Deal deal)
    {
        if (!HasProductFilter) return true;
        var dealProduct = deal?.Product;
        if (dealProduct == null) return false;

        return Products.Any(p => ProductFamilyUtils.IsAncestorOrSelf(p, dealProduct));
    }

    public bool MatchesActivity(Activity a)
    {
        if (a == null) return false;
        if (ActivityTypes.Count > 0 && (a.Type == null || !ActivityTypes.Any(t => t.Code == a.Type.Code)))
            return false;
        return MatchesDate(a.PlannedTo ?? a.DateCreated);
    }

    public bool MatchesDocument(GeneratedDocument document)
    {
        if (!HasActivityFilter) return true;
        if (document == null) return false;

        var activity = document.Activity;
        if (activity != null) return MatchesActivity(activity);

        return ActivityTypes.Count == 0 && MatchesDate(document.DateCreated);
    }

    private bool MatchesDate(DateTime date)
    {
        if (!After.HasValue && !Before.HasValue) return true;
        if (After.HasValue && date < After.Value) return false;
        if (Before.HasValue && date >= Before.Value.AddDays(1)) return false;
        return true;
    }

    public string ProductLabel => HasProductFilter ? string.Join(", ", Products.Select(p => p.Name)) : null;

    public List<string> ActivityTypeCodes => ActivityTypes.Select(t => t.Code).ToList();

    public string Describe()
    {
        var parts = new List<string>();
        if (HasProductFilter) parts.Add("products: " + ProductLabel);
        if (ActivityTypes.Count > 0) parts.Add("activity types: " + string.Join(", ", ActivityTypes.Select(t => t.Name)));
        if (After.HasValue) parts.Add($"from {After.Value:yyyy-MM-dd}");
        if (Before.HasValue) parts.Add($"to {Before.Value:yyyy-MM-dd}");
        return parts.Count == 0 ? "no filter" : string.Join("; ", parts);
    }
}

public class DealExportDto
{

    public int? FormatVersion { get; set; }
    public DateTimeOffset ExportedAt { get; set; }
    public string Product { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public List<string> ActivityTypes { get; set; } = new List<string>();
    public bool IncludeTranscripts { get; set; }
    public int DealCount { get; set; }
    public int ActivityCount { get; set; }
    public int DocumentCount { get; set; }
    public int SkippedCancelledActivities { get; set; }
    public List<DealDto> Deals { get; set; } = new List<DealDto>();
}

public class DealDto
{
    public string DealNumber { get; set; }
    public string Name { get; set; }
    public string ProductFamily { get; set; }
    public string Product { get; set; }
    public string PriceTier { get; set; }
    public string Currency { get; set; }
    public string CreatedFromDeal { get; set; }
    public string Stage { get; set; }
    public decimal? StageProbability { get; set; }
    public decimal Value { get; set; }
    public decimal Probability { get; set; }
    public string Owner { get; set; }
    public string Company { get; set; }
    public string Contact { get; set; }
    public string ContactEmail { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitEmptyCollections)]
    public List<DealContactDto> Contacts { get; set; } = new List<DealContactDto>();

    public string ExpectedClosure { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string ReasonForLossOrWin { get; set; }

    public DateTime DateCreated { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Description { get; set; }

    public List<DealItemDto> DealItems { get; set; } = new List<DealItemDto>();
    public List<DocumentDto> Documents { get; set; } = new List<DocumentDto>();
    public List<ActivityDto> Activities { get; set; } = new List<ActivityDto>();

    public List<CancelledActivityDto> CancelledActivities { get; set; } = new List<CancelledActivityDto>();

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public bool? AppendToExisting { get; set; }
}

public class DealContactDto
{
    public string Name { get; set; }
    public string Email { get; set; }
    public string Phone { get; set; }
    public string Role { get; set; }
}

public class DocumentDto
{
    public string DocumentNumber { get; set; }
    public string Name { get; set; }
    public string Product { get; set; }

    public string Activity { get; set; }

    public DateTime DateCreated { get; set; }

    public string Status { get; set; }
    public string Template { get; set; }
    public string Owner { get; set; }

    public DateTime? SignatureDate { get; set; }

    public bool CustomerSignature { get; set; }
    public bool PdfGenerated { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Body { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string ConfigStamp { get; set; }
}

public class DealItemDto
{
    public string Name { get; set; }

    public string PriceItemType { get; set; }

    public decimal Price { get; set; }
    public decimal? From { get; set; }
    public decimal? To { get; set; }
    public long? Count { get; set; }
    public bool Recurring { get; set; }

    public bool Optional { get; set; }

    public decimal AnnualValue { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Description { get; set; }

    public string PriceTier { get; set; }
    public string SourcePriceItem { get; set; }
    public bool Manual { get; set; }
}

public class CancelledActivityDto
{
    public string Key { get; set; }
    public string Name { get; set; }
    public string DefaultActivityName { get; set; }
    public string Type { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime? PlannedTo { get; set; }
    public string PreviousActivityKey { get; set; }
    public string PreviousDefaultActivityName { get; set; }
    public string PreviousState { get; set; }
    public string Source { get; set; }
    public string CreatedBy { get; set; }
}

public class ActivityDto
{

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string ConfigStamp { get; set; }

    public string Key { get; set; }

    public string Source { get; set; }
    public string CreatedBy { get; set; }
    public string PreviousActivityKey { get; set; }
    public string StepVisibility { get; set; }
    public string EvidenceKind { get; set; }
    public string Name { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Description { get; set; }
    public string DefaultActivityName { get; set; }
    public string Type { get; set; }
    public string State { get; set; }
    public string QualifiedProduct { get; set; }
    public string PriceTier { get; set; }
    public string DocumentNumber { get; set; }

    public bool? WaitingForPreviousActivity { get; set; }
    public DateTime? AiStart { get; set; }
    public DateTime? AiStop { get; set; }
    public string AiState { get; set; }

    public string DealStageAtCreation { get; set; }
    public DateTime? PlannedTo { get; set; }
    public DateTime? PlannedEnd { get; set; }
    public decimal Duration { get; set; }
    public DateTime DateCreated { get; set; }
    public string AssignedTo { get; set; }
    public bool HasAudio { get; set; }
    public string MeetingId { get; set; }
    public string VoipCallId { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public decimal? SentimentAnalysis { get; set; }

    public bool EmailSent { get; set; }

    public DateTime? EmailSentAt { get; set; }
    public string ErrorMessage { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string ApiPayload { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string AudioTranscript { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string ActivitySummary { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Assesment { get; set; }
}
