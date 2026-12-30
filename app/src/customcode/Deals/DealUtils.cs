namespace Closeveo;

public class DealUtils
{

    internal const int MaxEvidenceChars = 200_000;

    internal const string TranscriptOmitted =
        "(transcript omitted — the deal evidence would overflow; the summary and assessment above stand in for it)";

    internal const string AssessmentOmitted =
        "(assessment omitted — the deal evidence would overflow; the summary of the call stands in for it)";

    internal const int KeptNewestTranscripts = 2;

    private const string TranscriptLabel = "\nTranscript:\n";

    internal const string DealSummaryLabel = "Deal summary (written by the CRM from earlier activities; it can be out "
        + "of date - where an activity below says otherwise, the activity is right):\n";
    internal const string AssessmentLabel = "\nAssessment (our internal coaching note on this call: interpretation, "
        + "estimates and suggestions of ours, not statements of the customer):\n";
    internal const string OurEmailLabel = "\nOur e-mail to the customer (our words, not the customer's):\n";
    private const string RepNotesLabel = "\nRep-facing notes:\n";

    private const string LegacyDealSummaryLabel = "Deal summary (kept current by the CRM):\n";
    private const string LegacyAssessmentLabel = "\nAssessment:\n";

    public static string BuildDealEvidence(AppDatabase db, Deal deal)
        => BuildDealEvidence(db, deal, out _);

    internal static string BuildDealEvidence(AppDatabase db, Deal deal, out string fingerprintBasis)
    {
        var blocks = EvidenceBlocks(db, deal, includeTranscripts: true, exclude: null);

        var timing =
            $"Today: {DateTime.Now:d MMMM yyyy}\n" +
            $"Expected closure (as recorded on the deal): {(string.IsNullOrWhiteSpace(deal?.ExpectedClosure) ? "not set" : deal.ExpectedClosure)}\n";

        string Head(string summaryLabel) =>
            $"Customer company: {deal?.Company?.Name}\n" +
            $"Customer contact: {deal?.Contact?.Name} {deal?.Contact?.Surname} ({deal?.Contact?.Role})\n" +
            $"Product / solution: {deal?.Product?.Name}\n" +
            $"Deal owner: {deal?.Owner?.Name}\n" +
            $"Deal stage: {deal?.DealStage?.Code}\n" +
            timing + "\n" +
            $"{summaryLabel}{deal?.Description}\n\n";

        fingerprintBasis = Head(LegacyDealSummaryLabel) + string.Join("\n\n", blocks.Select(b => b.Basis));

        var head = Head(DealSummaryLabel);
        var sent = blocks.Where(b => !b.Duplicate).ToList();
        FitToBudget(sent, MaxEvidenceChars - head.Length, deal);

        return head + string.Join("\n\n", sent.Select(b => b.Render()));
    }

    private sealed class EvidenceBlock
    {
        public string Head;
        public string Assessment = "";
        public bool KeepAssessment = true;
        public string Transcript = "";
        public bool KeepTranscript = true;
        public string Basis;

        public bool Duplicate;

        public int Length => Render().Length;

        public string Render() => Head
            + (Assessment.Length == 0 ? "" : AssessmentLabel + (KeepAssessment ? Assessment : AssessmentOmitted))
            + (Transcript.Length == 0 ? "" : TranscriptLabel + (KeepTranscript ? Transcript : TranscriptOmitted));
    }

    private static void FitToBudget(List<EvidenceBlock> blocks, int budget, Deal deal)
    {

        int Total() => blocks.Sum(b => b.Length) + Math.Max(0, blocks.Count - 1) * 2;

        var total = Total();
        if (total <= budget)
            return;

        var before = total;
        var transcripts = blocks.Where(b => b.Transcript.Length > 0).ToList();
        var newest = transcripts.Skip(Math.Max(0, transcripts.Count - KeptNewestTranscripts)).ToList();

        int Drop(IEnumerable<EvidenceBlock> candidates, Func<EvidenceBlock, bool> isKept, Action<EvidenceBlock> drop)
        {
            var dropped = 0;
            foreach (var block in candidates)
            {
                if (total <= budget)
                    break;
                if (!isKept(block))
                    continue;
                drop(block);
                total = Total();
                dropped++;
            }
            return dropped;
        }

        var olderTranscripts = Drop(transcripts.Where(b => !newest.Contains(b)), b => b.KeepTranscript, b => b.KeepTranscript = false);
        var assessments = Drop(blocks.Where(b => b.Assessment.Length > 0), b => b.KeepAssessment, b => b.KeepAssessment = false);
        var newestTranscripts = Drop(newest, b => b.KeepTranscript, b => b.KeepTranscript = false);

        App.Log.Warning($"BuildDealEvidence: deal '{deal?.Name}' — the evidence would be {before} characters, over the "
            + $"{MaxEvidenceChars} budget; omitted {olderTranscripts + newestTranscripts} of {transcripts.Count} transcripts "
            + $"({newestTranscripts} of the newest {newest.Count}) and {assessments} assessments, {total} characters remain.");

        if (total > budget)
            App.Log.Warning($"BuildDealEvidence: deal '{deal?.Name}' — still {total} characters without any transcript "
                + "or assessment; sent as it is.");
    }

    internal static List<string> ActivityHistoryBlocks(AppDatabase db, Deal deal, bool includeTranscripts,
        Activity exclude = null)
        => EvidenceBlocks(db, deal, includeTranscripts, exclude).Where(b => !b.Duplicate).Select(b => b.Render()).ToList();

    private static List<EvidenceBlock> EvidenceBlocks(AppDatabase db, Deal deal, bool includeTranscripts,
        Activity exclude)
    {
        var activities = DealEvidence.ActivitiesOf(db, deal).Where(a => a != exclude).ToList();
        var ids = new HashSet<Guid>(activities.Select(a => a.Id));

        return activities.Select(a =>
        {
            var result = new EvidenceBlock();
            var block = $"Activity: {a.Name} (type {a.Type?.Name}, state {a.ActivityState?.Code}, planned {a.PlannedTo:yyyy-MM-dd})";

            if (IsDocumentStep(a))
            {
                var document = a?.GeneratedDocument;
                if (document != null)
                    block += $"\nDocument: {document.DocumentNumber} ({document.DocumentStatus?.Code})";
                result.Head = block;
                result.Basis = block;
                return result;
            }

            if (!string.IsNullOrWhiteSpace(a.ApiPayload))
                block += $"\nNumbers captured on the call (JSON):\n{a.ApiPayload}";
            var summary = ActivityUtils.SummaryOf(db, a);
            if (!string.IsNullOrWhiteSpace(summary))
                block += $"\nSummary:\n{summary}";

            var basis = block;
            var head = block;

            var blockAssessment = ActivityEvidence.AssessmentOf(db, a);
            if (!string.IsNullOrWhiteSpace(blockAssessment))
            {
                basis += LegacyAssessmentLabel + blockAssessment;
                result.Assessment = blockAssessment;
            }

            var callEvidence = includeTranscripts ? ActivityEvidence.CallEvidence(db, a) : null;
            var hasCallEvidence = !string.IsNullOrWhiteSpace(callEvidence);

            var repText = RepText(a, out var isCallScriptOnly);
            if (!string.IsNullOrWhiteSpace(repText))
            {
                basis += RepNotesLabel + repText;

                if (LooksLikeTranscript(repText) && !hasCallEvidence)
                {
                    if (includeTranscripts)
                    {
                        head += RepNotesLabel + "a transcript, below.";
                        result.Transcript = repText;
                    }
                    else
                        head += RepNotesLabel + "a transcript (not included here).";
                }
                else
                    head += (a.Type == ActivityType.OutgoingEmail ? OurEmailLabel : RepNotesLabel) + repText;
            }
            else if (isCallScriptOnly)
            {
                const string scriptOnly = "\nRep-facing script: the pre-call template only, nothing added by the rep (NOT evidence).";
                basis += scriptOnly;
                head += scriptOnly;
            }

            if (hasCallEvidence)
            {
                basis += TranscriptLabel + callEvidence;
                result.Transcript = callEvidence;
            }

            result.Duplicate = StepRunner.IsAssessmentStep(a.DefaultActivity)
                && a.PreviousActivity != null
                && ids.Contains(a.PreviousActivity.Id)
                && ActivityEvidence.FindAssessmentChild(db, a.PreviousActivity)?.Id == a.Id;

            result.Head = head;
            result.Basis = basis;
            return result;
        }).Concat(DocumentBlocks(db, deal)).ToList();
    }

    private static List<EvidenceBlock> DocumentBlocks(AppDatabase db, Deal deal) =>
        deal == null
            ? new List<EvidenceBlock>()
            : db.GeneratedDocumentSet
                .Where(d => d.Deal == deal && d.Activity == null && d.DocumentStatus != DocumentStatus.CANCELED && d.DocumentStatus != DocumentStatus.NEW)
                .OrderBy(d => d.DateCreated).ToList()
                .Select(d => $"Document: {d.DocumentNumber} {d.DocumentType?.Name} ({d.DocumentStatus?.Code}, {d.DateCreated:yyyy-MM-dd})")
                .Select(text => new EvidenceBlock { Head = text, Basis = text })
                .ToList();

    internal static bool LooksLikeTranscript(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var plain = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", " ").TrimStart();
        return plain.StartsWith("Transcript", StringComparison.OrdinalIgnoreCase)
            || plain.StartsWith("Přepis", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDocumentStep(Activity a)
    {
        if (a.Type == ActivityType.Document)
            return true;

        var da = a?.DefaultActivity;
        return !StepRunner.IsPlainActivity(da) && da.StepOperation == StepOperation.DOCUMENT_FILL;
    }

    internal static DateTime GetDeadline(int daysOffset = 4)
    {
        var deadline = DateTime.Today.AddDays(daysOffset).AddHours(14);

        deadline = deadline.DayOfWeek switch
        {
            DayOfWeek.Saturday => deadline.AddDays(2),
            DayOfWeek.Sunday => deadline.AddDays(1),
            _ => deadline
        };

        return deadline;
    }

    internal static void GenerateDescriptionFromActivities(AppDatabase db, Deal deal, bool onlySuccessful = false)
    {
        var activities = DealEvidence.ActivitiesOf(db, deal, onlySuccessful: onlySuccessful);

        if (activities.Length == 0)
        {
            App.Log.Warning($"GenerateDescriptionFromActivities: deal '{deal.Name}' has no activities; description unchanged.");
            return;
        }

        var blocks = new List<string>();
        var anyEvidence = false;
        foreach (var a in activities)
        {
            var evidence = ActivityEvidence.CallEvidence(db, a);
            var summary = ActivityUtils.SummaryOf(db, a);
            var repText = RepText(a, out _);
            var hasPayload = !string.IsNullOrWhiteSpace(a.ApiPayload);
            var hasEvidence = !string.IsNullOrWhiteSpace(evidence) || !string.IsNullOrWhiteSpace(summary)
                || !string.IsNullOrWhiteSpace(repText) || hasPayload;
            anyEvidence |= hasEvidence;

            var block = $"Activity: {a.Name} (type {a.Type?.Name}, planned {a.PlannedTo:yyyy-MM-dd})";
            if (!hasEvidence)
            {
                block += "\n(No recording, notes or captured numbers — the rep's pre-call script template is NOT evidence and is left out.)";
                blocks.Add(block);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(repText))
                block += $"\nRep-facing notes:\n{repText}";
            if (hasPayload)
                block += $"\nNumbers captured on the call (JSON):\n{a.ApiPayload}";
            if (!string.IsNullOrWhiteSpace(summary))
                block += $"\nSummary:\n{summary}";
            if (!string.IsNullOrWhiteSpace(evidence))
                block += $"\nTranscript:\n{evidence}";
            blocks.Add(block);
        }

        if (!anyEvidence)
        {
            App.Log.Info($"GenerateDescriptionFromActivities: deal '{deal.Name}' has {activities.Length} activities but no evidence yet "
                + "(no transcript, summary, notes or captured numbers); description unchanged — pre-call scripts are not evidence.");
            return;
        }

        var input =
 $"Current deal description:\n{deal.Description}\n\n" +
 $"Activities:\n{string.Join("\n\n", blocks)}";

        try
        {

            var prompt = ProductSettings.DealSummaryPrompt(deal.Product);
            if (prompt == null)
                prompt = PromptLookup.Require(db, DefaultPromptFor.DEAL, null, "the deal description (the product's Deal Summary Prompt)");
            App.Log.Debug($"GenerateDescriptionFromActivities: deal '{deal.Name}' on prompt '{prompt.Name}'.");
            string summary;
            using (AiCostLedger.For(deal: deal, label: prompt.Name))
                summary = AiService.Run(db, prompt, input);

            if (string.IsNullOrWhiteSpace(summary))
                throw new BusinessException(App.Translations.Deals.ModelReturnedEmptyResponse);

            var previousDescription = deal.Description;
            deal.Description = HtmlUtils.AsDealDocument(deal, summary);

            try
            {
                db.SaveChanges();
            }
            catch
            {

                deal.Description = previousDescription;
                throw;
            }

            App.Log.Info($"GenerateDescriptionFromActivities: regenerated description for deal '{deal.Name}' from {activities.Length} activities.");
        }
        catch (Exception ex)
        {

            App.Log.Error($"GenerateDescriptionFromActivities failed for deal '{deal.Name}'", ex);
            throw new BusinessException(Texts.Format(App.Translations.Deals.DealDescriptionCouldRegenerated, ex.Message));
        }
    }

    private static string RepText(Activity a, out bool isCallScriptOnly)
    {
        isCallScriptOnly = false;
        var description = a?.Description;
        if (string.IsNullOrWhiteSpace(description))
            return null;

        var isCall = a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting;
        if (!isCall || !StepRunner.IsPlainActivity(a?.DefaultActivity))
            return WidgetGuard.Summarize(description);

        var additions = ActivityEvidence.ExtractRepAdditions(a, out _);
        isCallScriptOnly = string.IsNullOrWhiteSpace(additions);
        return isCallScriptOnly ? null : WidgetGuard.Summarize(additions);
    }

    internal static DealSetting[] GetEntrySettings(AppDatabase db, Product product, DealStage stage)
    {
        var exact = EntrySettingsOf(db, product, stage);
        if (exact.Length > 0)
            return exact;

        var root = ProductFamilyUtils.Root(product);
        if (root != null && product != null && root.Id != product.Id)
        {
            var inherited = EntrySettingsOf(db, root, stage);
            if (inherited.Length > 0)
                return inherited;
        }

        return EntrySettingsOf(db, null, stage);
    }

    private static DealSetting[] EntrySettingsOf(AppDatabase db, Product product, DealStage stage)
        => (product == null
                ? db.DealSettingSet.Where(s => s.Product == null && s.DealStage == stage && s.DefaultActivity != null && !s.Archived)
                : db.DealSettingSet.Where(s => s.Product == product && s.DealStage == stage && s.DefaultActivity != null && !s.Archived))
            .ToArray()
            .Where(s => !s.DefaultActivity.Archived)
            .ToArray();

    internal static DealStage ResolveEntryStage(AppDatabase db, Product product)
    {
        var candidates = new[] { DealStage._2DEMO, DealStage._3TRIAL, DealStage._4SALES, DealStage._1SCREENING };

        foreach (var stage in candidates)
            if (GetEntrySettings(db, product, stage).Length > 0)
                return stage;

        return DealStage._2DEMO;
    }

    internal static Deal FindLinkedDeal(AppDatabase db, Deal source, Product product)
    {
        if (db == null || source == null || product == null)
            return null;

        return db.DealSet.FirstOrDefault(d => d.CreatedFromDeal == source
            && d.Product == product
            && d.DealStage != DealStage._7WON
            && d.DealStage != DealStage._9LOST
            && d.DealStage != DealStage._8MERGED);
    }

    internal static List<Deal> OpenDealsOfCustomer(AppDatabase db, Deal deal)
    {
        var result = new List<Deal>();
        if (db == null || deal == null)
            return result;

        void Add(IEnumerable<Deal> found)
        {
            foreach (var d in found)
                if (d.Id != deal.Id && !result.Any(r => r.Id == d.Id))
                    result.Add(d);
        }

        var open = Scope.OfTenant(db, deal.Tenant, db.DealSet)
            .Where(d => d.DealStage != DealStage._7WON && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED);
        var company = deal.Company;
        var contact = deal.Contact;
        var parent = deal.CreatedFromDeal;
        if (company != null)
            Add(open.Where(d => d.Company == company).ToList());
        if (contact != null)
            Add(open.Where(d => d.Contact == contact).ToList());
        Add(open.Where(d => d.CreatedFromDeal == deal).ToList());
        if (parent != null)
            Add(open.Where(d => d == parent).ToList());
        return result.OrderBy(d => d.Name).ToList();
    }

    internal static Deal EnsureLinkedDeal(AppDatabase db, Deal source, Product product,
        AppUser fallbackOwner, PriceTier tier, out string notice)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (source == null)
            throw new BusinessException(App.Translations.Deals.SourceDealMissing);
        if (source.DealStage == DealStage._8MERGED)
            throw new BusinessException(App.Translations.Deals.MergedDealLocked);
        if (DealQualification.IsInquiry(source))
            throw new BusinessException(App.Translations.Deals.CannotCreateLinkedFromInquiry);
        if (product == null)
            throw new BusinessException(App.Translations.Deals.SelectFollowUpProduct);
        if (source.Product?.Id == product.Id)
            throw new BusinessException(App.Translations.Deals.FollowUpDealMustHave);
        if (ProductFamilyUtils.HasChildren(db, product))
            throw new BusinessException(Texts.Format(App.Translations.Deals.ProductOnlyFamilyRootSelect, product.Name));

        var existing = FindLinkedDeal(db, source, product);
        if (existing != null)
        {

            if (DealLinks.Link(source, existing))
                db.SaveChangesWithoutEventPropagation();
            notice = DescribeLinkedDeal(db, existing);
            App.Log.Debug($"EnsureLinkedDeal: '{source.Name}' already has the follow-up '{existing.Name}' for '{product.Name}'.");
            return existing;
        }

        var stage = ResolveEntryStage(db, product);

        var linked = DealQualification.AddDeal(db, stage, item =>
        {
            item.Name = $"{source.Name} - {product.Name}";
            item.Company = source.Company;
            item.Contact = source.Contact;

            item.Owner = source.Owner ?? UserUtils.ResolveDealOwner(db, current: fallbackOwner);
            item.Product = product;
            item.CreatedFromDeal = source;
        });

        db.SaveChanges();

        if (DealLinks.Link(source, linked))
            db.SaveChangesWithoutEventPropagation();

        var created = 0;
        try
        {
            created = CreateEntryActivities(db, linked);
        }
        catch (Exception ex)
        {
            App.Log.Error($"EnsureLinkedDeal: the entry activities of deal '{linked.Name}' could not be created", ex);
        }

        CopyTierToLinkedDeal(db, linked, product, tier);

        notice = DescribeLinkedDeal(db, linked);

        App.Log.Info($"EnsureLinkedDeal: '{source.Name}' → '{linked.Name}' (product '{product.Name}', "
            + $"stage '{stage?.Code ?? "-"}', {created} activity(ies))");

        return linked;
    }

    private static string DescribeLinkedDeal(AppDatabase db, Deal linked)
    {

        var planned = db.ActivitySet.Count(a => a.Deal == linked && a.ActivityState != ActivityState.CANCEL);

        return planned > 0
                        ? Texts.Format(App.Translations.Deals.ContinuesOnLinked, linked.Name, linked.DealStage?.Code ?? "-", planned)
            : Texts.Format(App.Translations.Deals.ContinuesOnLinkedNoTemplate, linked.Name, linked.DealStage?.Code ?? "-");
    }

    private static void CopyTierToLinkedDeal(AppDatabase db, Deal linked, Product product, PriceTier tier)
    {
        if (tier == null || tier.Archived || tier.Product?.Id != product.Id)
            return;

        try
        {
            var copied = ApplyPriceTier(db, linked, tier);
            App.Log.Info($"EnsureLinkedDeal: deal '{linked.Name}' price tier → '{tier.Name}', {copied} item(s) copied.");
        }
        catch (Exception ex)
        {

            App.Log.Error($"EnsureLinkedDeal: price tier '{tier.Name}' could not be applied to deal '{linked.Name}' "
                + "— set it on the new deal by hand", ex);
        }
    }

    public static int StartManualDeal(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null || deal.Product == null)
            return 0;

        foreach (var stage in new[] { DealStage._1SCREENING, DealStage._2DEMO, DealStage._3TRIAL, DealStage._4SALES })
        {
            if (GetEntrySettings(db, deal.Product, stage).Length == 0)
                continue;
            if (deal.DealStage != stage)
            {
                deal.DealStage = stage;
                db.SaveChanges();
            }
            return CreateEntryActivities(db, deal);
        }
        return 0;
    }

    public static int StartInquiry(AppDatabase db, Deal deal, DateTime? meetingStart = null, DateTime? meetingEnd = null,
        string calendarUid = null, string onlineUrl = null)
    {
        if (db == null || deal == null || deal.InquirySource == null || deal.Owner == null)
            return 0;

        var templates = InquiryUtils.EntryTemplatesOf(deal.InquirySource).ToList();
        if (templates.Count == 0)
            return 0;

        foreach (var template in templates)
        {
            var assignee = template.DefaultAssignmentTo ?? deal.Owner ?? deal.InquirySource.DefaultUser;
            var booked = meetingStart.HasValue
                && (template.Type == ActivityType.Meeting || template.Type == ActivityType.PhoneCall);
            var plannedTo = booked ? meetingStart.Value : CallPlanner.PlanFor(assignee, DateTime.Now.AddDays(template.DaysOffset));
            var plannedEnd = booked ? meetingEnd : null;
            var born = new Activity
            {
                Name = ActivityUtils.ComposeActivityName(template.Name, deal, deal.Contact),
                AssignedTo = assignee,
                PlannedTo = plannedTo,
                PlannedEnd = plannedEnd,
                Duration = plannedEnd.HasValue ? (decimal)(plannedEnd.Value - plannedTo).TotalMinutes : CallPlanner.TemplateDuration(template),
                Description = template.Description ?? "",
                Deal = deal,
                Contact = deal.Contact,
                Type = template.Type,
                DealStage = DealStage._0NONE,
                DefaultActivity = template,
                Tenant = deal.Tenant,
            };
            if (booked && (!string.IsNullOrWhiteSpace(calendarUid) || !string.IsNullOrWhiteSpace(onlineUrl)))
            {
                if (!string.IsNullOrWhiteSpace(calendarUid))
                    born.MeetingCalendarId = calendarUid;
                if (!string.IsNullOrWhiteSpace(onlineUrl))
                    born.MeetingOnlineUrl = onlineUrl;
                born.MeetingProvider = ActivityMeetingProvider.Other;
            }

            AiOwnership.ApplyBirthState(db, born, template);
            var activity = db.ActivitySet.Add(born);
            ProductFamilyUtils.SeedFromDeal(db, activity);
        }

        db.SaveChanges();
        return templates.Count;
    }

    internal static int CreateEntryActivities(AppDatabase db, Deal deal, Activity previousActivity = null)
    {
        if (deal == null || deal.Owner == null)
            return 0;

        var settings = GetEntrySettings(db, deal.Product, deal.DealStage);
        foreach (var setting in settings)
        {
            var template = setting.DefaultActivity;
            var born = new Activity
            {
                Name = ActivityUtils.ComposeActivityName(template.Name, deal, deal.Contact),
                AssignedTo = template.DefaultAssignmentTo ?? deal.Owner,
                PlannedTo = CallPlanner.PlanFor(template.DefaultAssignmentTo ?? deal.Owner, DateTime.Now.AddDays(template.DaysOffset)),
                Duration = CallPlanner.TemplateDuration(template),
                Description = template.Description ?? "",
                Deal = deal,
                Contact = deal.Contact,
                Type = template.Type,
                DealStage = deal.DealStage,
                DefaultActivity = template,
                PreviousActivity = previousActivity
            };

            AiOwnership.ApplyBirthState(db, born, template);
            var activity = db.ActivitySet.Add(born);

            ProductFamilyUtils.SeedFromDeal(db, activity);
        }

        db.SaveChanges();
        return settings.Length;
    }

    public static int ApplyPriceTier(AppDatabase db, Deal deal, PriceTier priceTier)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (deal == null)
            throw new ArgumentNullException(nameof(deal));

        lock (DealGate(deal))
        {
            return ApplyPriceTierUnlocked(db, deal, priceTier);
        }
    }

    public static bool CompleteFromPriceItem(DealItem item)
    {
        var source = item?.PriceItem;
        if (source == null) return false;
        var changed = item.Optional != source.Optional || item.Order != source.Order || item.OrderGroup != source.OrderGroup
            || item.ErpAsOffer != source.ErpAsOffer || item.InvoiceOnCompletion != source.InvoiceOnCompletion;
        item.Optional = source.Optional;
        item.Order = source.Order;
        item.OrderGroup = source.OrderGroup;
        item.ErpAsOffer = source.ErpAsOffer;
        item.InvoiceOnCompletion = source.InvoiceOnCompletion;
        return changed;
    }

    public static int ReplacePriceTier(AppDatabase db, Deal deal, PriceTier priceTier)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (deal == null)
            throw new ArgumentNullException(nameof(deal));
        lock (DealGate(deal))
        {
            return ApplyPriceTierUnlocked(db, deal, priceTier, replace: true);
        }
    }

    private static readonly Dictionary<Guid, object> GateByDeal = new Dictionary<Guid, object>();

    private static object DealGate(Deal deal)
    {
        lock (GateByDeal)
        {
            if (!GateByDeal.TryGetValue(deal.Id, out var gate))
            {
                gate = new object();
                GateByDeal[deal.Id] = gate;
            }
            return gate;
        }
    }

    private static int ApplyPriceTierUnlocked(AppDatabase db, Deal deal, PriceTier priceTier, bool replace = false)
    {
        if (priceTier != null)
        {
            if (priceTier.Archived)
                throw new InvalidOperationException(Texts.Format(App.Translations.Deals.TierArchived, priceTier.Name));
            if (deal.Product == null)
                throw new InvalidOperationException(App.Translations.Deals.SelectProductBeforeTier);
            if (priceTier.Product?.Id != deal.Product.Id)
                throw new InvalidOperationException(Texts.Format(App.Translations.Deals.TierNotOfProduct, priceTier.Name, deal.Product.Name));
        }

        var tierChanged = deal.PriceTier?.Id != priceTier?.Id;

        if (priceTier != null && ProductSettings.RepPicksPriceItems(deal.Product))
        {
            if (!tierChanged && !replace)
                return 0;
            deal.PriceTier = priceTier;
            var tierItems = db.PriceItemSet.Where(i => i.PriceTier == priceTier).ToArray();
            var rows = db.DealItemSet
                .Where(i => i.Deal == deal && i.PriceItem != null)
                .ToArray()
                .Where(i => (i.PriceItem?.PriceTier?.Product?.Id ?? i.PriceTier?.Product?.Id) == deal.Product.Id)
                .ToArray();
            foreach (var row in rows)
            {
                var source = tierItems.FirstOrDefault(i => string.Equals((i.Name ?? "").Trim(), (row.Name ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                if (source == null)
                    continue;

                row.PriceItem = source;
                row.PriceTier = priceTier;
                row.Price = source.Price;
                row.PriceItemType = source.PriceItemType;
                row.From = source.From;
                row.To = source.To;
            }
            db.SaveChanges();
            DealValueUtils.Recalculate(db, deal);
            db.SaveChanges();
            return 0;
        }

        if (replace && priceTier != null)
        {
            var own = db.DealItemSet
                .Where(i => i.Deal == deal && i.PriceItem != null)
                .ToArray()
                .Where(i => (i.PriceItem?.PriceTier?.Product?.Id ?? i.PriceTier?.Product?.Id) == deal.Product?.Id)
                .ToArray();
            foreach (var item in own)
                db.DealItemSet.Delete(item);
            if (own.Length > 0)
                db.SaveChanges();
            tierChanged = true;
        }

        if (priceTier == null)
        {
            if (!tierChanged && !db.DealItemSet.Any(i => i.Deal == deal && i.PriceItem != null))
                return 0;

            foreach (var item in db.DealItemSet.Where(i => i.Deal == deal && i.PriceItem != null).ToArray())
                db.DealItemSet.Delete(item);

            deal.PriceTier = null;
            db.SaveChanges();
            DealValueUtils.Recalculate(db, deal);
            db.SaveChanges();
            return 0;
        }

        if (!tierChanged && db.DealItemSet.Any(i => i.Deal == deal && i.PriceItem != null))
            return 0;

        if (tierChanged && !replace)
        {
            var foreign = db.DealItemSet
                .Where(i => i.Deal == deal && i.PriceItem != null)
                .ToArray()
                .Where(i => i?.PriceItem?.PriceTier?.Id != priceTier.Id)
                .ToArray();

            foreach (var item in foreign)
                db.DealItemSet.Delete(item);

            if (foreign.Length > 0)
            {

                db.SaveChanges();
                App.Log.Info($"ApplyPriceTier: deal '{deal.Name}' switches to price tier '{priceTier.Name}' — "
                    + $"{foreign.Length} catalogue item(s) of the previous tier removed "
                    + $"({string.Join(", ", foreign.Select(f => $"'{f.Name}'"))}). Manual rows stay.");
            }
        }

        var existing = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        var existingPriceItemIds = existing
            .Where(i => i.PriceItem != null)
            .Select(i => i.PriceItem.Id)
            .ToHashSet();
        var existingNames = existing
            .Select(i => (i.Name ?? "").Trim())
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = db.PriceItemSet
            .Where(i => i.PriceTier == priceTier)
            .ToArray()
            .Where(i => !existingPriceItemIds.Contains(i.Id) && !existingNames.Contains((i.Name ?? "").Trim()))
            .OrderBy(i => i.Order)
            .ThenBy(i => i.Name)
            .ToArray();

        if (!tierChanged && missing.Length == 0)
            return 0;

        deal.PriceTier = priceTier;

        foreach (var source in missing)
            db.DealItemSet.Add(ItemFrom(deal, priceTier, source));

        db.SaveChanges();
        DealValueUtils.Recalculate(db, deal);
        db.SaveChanges();
        return missing.Length;
    }

    private static DealItem ItemFrom(Deal deal, PriceTier priceTier, PriceItem source) => new DealItem
    {
        Deal = deal,
        PriceTier = priceTier,
        PriceItem = source,
        Name = source.Name ?? "",
        PriceItemType = source.PriceItemType,
        Price = source.Price,
        From = source.From,
        To = source.To,
        Count = source.Count,
        Recurring = source.Recurring,
        Description = source.Description ?? "",

        Order = source.Order,

        OrderGroup = source.OrderGroup,

        BillingMonths = source.BillingMonths,

        Optional = source.Optional,

        ErpAsOffer = source.ErpAsOffer,
        InvoiceOnCompletion = source.InvoiceOnCompletion,
        Unit = source.Unit ?? "",

        DeliveryKind = source.DeliveryKind,
    };

    internal static bool EnsureItemOf(AppDatabase db, Deal deal, PriceItem source)
    {
        if (db == null || deal == null || source == null)
            return false;
        var product = source.Product ?? source.PriceTier?.Product;
        if (deal.Product == null || product == null || !ProductFamilyUtils.IsSameFamily(deal.Product, product))
        {
            App.Log.Warning($"EnsureItemOf: price list row '{source.Name}' is not of the process of deal '{deal.Name}', nothing added.");
            return false;
        }

        lock (DealGate(deal))
        {
            var name = (source.Name ?? "").Trim();
            var held = db.DealItemSet.Where(i => i.Deal == deal).ToArray()
                .Any(i => i.PriceItem?.Id == source.Id
                    || (name.Length > 0 && string.Equals((i.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)));
            if (held)
                return false;

            db.DealItemSet.Add(ItemFrom(deal, source.PriceTier, source));
            db.SaveChanges();
            DealValueUtils.Recalculate(db, deal);
            db.SaveChanges();
            App.Log.Info($"EnsureItemOf: deal '{deal.Name}' got the price list row '{source.Name}'.");
            return true;
        }
    }

    public static void AlignContactWithCompany(AppDatabase db, Deal deal)
    {
        if (db == null || deal?.Company == null || deal.Contact == null)
            return;
        var contactCompany = deal.Contact.Company;
        if (contactCompany == null || contactCompany.Id == deal.Company.Id)
            return;

        var company = deal.Company;
        var candidates = db.ContactSet.Where(c => c.Company == company).ToList();
        if (candidates.Count == 1)
        {
            App.Log.Info($"AlignContactWithCompany: deal '{deal.Name}' moved to company '{company.Name}' - contact "
                + $"'{deal.Contact.Name} {deal.Contact.Surname}' ({contactCompany.Name}) replaced by '{candidates[0].Name} {candidates[0].Surname}'.");
            deal.Contact = candidates[0];
            db.SaveChanges();
            return;
        }

        App.Log.Info($"AlignContactWithCompany: deal '{deal.Name}' moved to company '{company.Name}' but its contact "
            + $"'{deal.Contact.Name} {deal.Contact.Surname}' belongs to '{contactCompany.Name}' and the new company has "
            + $"{candidates.Count} contacts - left for the rep (the deal page warns).");
    }

    public static bool ContactMatchesCompany(Deal deal)
        => deal == null || ContactMatchesCompany(deal.Contact, deal.Company);

    public static bool ContactMatchesCompany(Contact contact, Company company)
        => contact == null || company == null || contact.Company == null || contact.Company.Id == company.Id;

    public static void ApplySelectedPriceTier(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null || deal.PriceTier == null)
            return;

        if (deal.PriceTier.Archived)
        {
            App.Log.Debug($"ApplySelectedPriceTier: deal '{deal.Name}' keeps the archived price tier "
                + $"'{deal.PriceTier.Name}' — nothing to apply; choose a live tier to replace it.");
            return;
        }

        try
        {
            var added = ReplacePriceTier(db, deal, deal.PriceTier);
            if (added > 0)
                App.Log.Info($"ApplySelectedPriceTier: deal '{deal.Name}' price tier '{deal.PriceTier.Name}' → {added} items added.");
        }
        catch (Exception ex)
        {
            App.Log.Error($"ApplySelectedPriceTier: price tier '{deal.PriceTier?.Name ?? "-"}' cannot be applied to deal '{deal.Name}'", ex);
        }
    }

    public static IReadOnlyList<PriceLine> ReadPriceLines(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null)
            return new List<PriceLine>();

        return db.DealItemSet
            .Where(i => i.Deal == deal)
            .ToArray()

            .OrderBy(i => i.Order)
            .ThenByDescending(i => i.Recurring)
            .ThenByDescending(i => i.Price)
            .ThenBy(i => i.Name)
            .Select(i => new PriceLine
            {
                Name = i.Name,
                Description = i.Description,
                Type = i.PriceItemType?.Code,
                Price = i.Price,
                From = i.From,
                To = i.To,
                Count = i.Count,
                Recurring = i.Recurring,
                ValidFrom = i.ValidFrom,
                NextBilling = i.NextBilling,
                EndOfMonthBilling = i.EndOfMonthBilling,
                Manual = i.PriceItem == null,
                SourceTier = i.PriceItem?.PriceTier?.Name,
                Optional = i.Optional,
            })
            .ToList();
    }

    public static class DealValueUtils
    {

        public static decimal AnnualValue(DealItem item)
            => item == null ? 0m : AnnualValue(item.PriceItemType?.Code, item.Recurring, item.Price, item.From, item.Count);

        public static decimal AnnualValue(string typeCode, bool recurring, decimal price, decimal from, long count)
        {
            var period = recurring ? 12m : 1m;

            if (typeCode == PriceItemTypeCodes.Unit)
                return count > 0 ? price * count * period : 0m;

            var unit = typeCode == PriceItemTypeCodes.Band && from > 0m ? from : price;
            var quantity = count > 0 ? count : 1L;

            return unit * quantity * period;
        }

        public static decimal CalculateAnnualValue(Deal deal)
            => deal?.DealItems == null ? 0m : deal.DealItems.Sum(AnnualValue);

        public static decimal CalculateAnnualValue(AppDatabase db, Deal deal)
        {
            if (db == null || deal == null)
                return 0m;

            var ordered = SalesOrders.OrderedValue(db, deal);
            if (ordered.HasValue)
                return ordered.Value;

            return db.DealItemSet
                .Where(i => i.Deal == deal)
                .ToArray()
                .Sum(AnnualValue);
        }

        public static decimal Recalculate(Deal deal)
        {
            var value = CalculateAnnualValue(deal);
            if (deal != null)
                deal.Value = value;
            return value;
        }

        public static decimal Recalculate(AppDatabase db, Deal deal)
        {
            var value = CalculateAnnualValue(db, deal);
            if (deal != null)
                deal.Value = value;
            return value;
        }
    }

    public static void NotifyNewDeal(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return;

        using var language = Texts.For(deal.Tenant);
        var emailTemplate = new TemplateObject.MainNotifyModel
        {
            Title = App.Translations.Notify.NewDealTitle,
            Message = App.Translations.Notify.NewDealMessage,
            Content = AppTemplates.Notify.NewDeal.Render(deal),
            Link = $"{App.Urls.Pages.Deal_detail.Generate(deal)}"
        };

        var body = AppTemplates.Notify.Main.Render(emailTemplate);
        var subject = Texts.Format(App.Translations.Notify.NewDealSubject, deal.Name);

        foreach (var user in db.AppUserSet.Where(u => u.Account != deal.UserCreated))
        {
            try
            {
                MailQueueUtils.EnqueueNotification(db, user.Email, subject, body);
            }
            catch (Exception ex)
            {
                App.Log.Error($"NotifyNewDeal: the notification of '{deal.Name}' for {user.Email} could not be queued", ex);
            }
        }
    }

    public static bool CompanyAndProductLocked(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return false;

        return deal.DealStage == DealStage._7WON || deal.DealStage == DealStage._8MERGED;
    }
}
