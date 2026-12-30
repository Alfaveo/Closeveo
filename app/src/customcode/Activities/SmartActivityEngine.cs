namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class SmartActivityEngine
{
    internal const string AutoFollowUpMarker = "Follow-up k dokumentu:";

    private static readonly ConcurrentDictionary<string, bool> RecapDecisionCache = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

    internal static Func<string, bool?> RecapGateOverride = null;

    internal static Action<AppDatabase, Activity> InviteDraftOverride = null;

    internal const string RecapGateContract =
        "You decide whether a sales call/meeting merits sending a customer-facing recap e-mail.\n"
        + "Return ONLY JSON (no markdown, no explanation): {\"needsRecapEmail\": true|false, \"reason\": \"short reason\"}\n"
        + "Return true ONLY when the call contained substantive business discussion worth documenting in writing for the customer "
        + "(product demo, offer/pricing discussion, detailed technical requirements, commercial decision).\n"
        + "Return false for: short logistical or scheduling calls (e.g. agreeing on a date/time for a demo or Teams call: that gets a meeting invitation, NOT a recap e-mail), "
        + "rescheduling, quick check-ins, ringing/voicemail/wrong number, operational support calls, or when no substantive commercial content was discussed.";

    public static bool ShouldDraftRecapEmail(AppDatabase db, Activity call, string evidence = null)
    {
        if (call == null)
            return false;

        if (Transcription.IsNoConversation(call.AudioTranscript))
            return false;

        if (CallEvidenceRunner.IsShortOrUnheldCall(call))
            return false;

        var rawEvidence = !string.IsNullOrWhiteSpace(evidence)
            ? evidence
            : (ActivityEvidence.SummaryOf(db, call) ?? ActivityEvidence.CallEvidence(db, call) ?? "");
        var plainEvidence = ActivityEvidence.PlainText(rawEvidence).Trim();
        var isSalesNotes = ActivityEvidence.IsSalesNotes(call.AudioTranscript);

        if (plainEvidence.Length < ActivityChain.ThinEvidenceChars && !isSalesNotes)
            return false;

        var rawTranscriptChars = !string.IsNullOrWhiteSpace(call.AudioTranscript) && !isSalesNotes
            ? ActivityEvidence.PlainText(call.AudioTranscript).Trim().Length
            : 0;

        var name = (call.Name ?? "").Trim();
        var isIncomingOperationalCall = call.Type == ActivityType.PhoneCall
            && call.DefaultActivity == null
            && (call.Source == ActivitySource.Voip
                || name.StartsWith("Příchozí hovor", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Incoming call", StringComparison.OrdinalIgnoreCase));
        if (isIncomingOperationalCall && (plainEvidence.Length < 900 || (rawTranscriptChars > 0 && rawTranscriptChars < 1500)))
            return false;

        var clickSource = VoipApi.ClickToCallSource();
        var isQuickClickToCall = call.Type == ActivityType.PhoneCall
            && clickSource != null
            && call.Source == clickSource
            && (plainEvidence.Length < 900 || (rawTranscriptChars > 0 && rawTranscriptChars < 1500));
        if (isQuickClickToCall)
            return false;

        var fp = StepRunner.Fingerprint("recap-gate", $"{call.Id}:{plainEvidence.Length}:{plainEvidence.Substring(0, Math.Min(400, plainEvidence.Length))}");
        if (RecapDecisionCache.TryGetValue(fp, out var cached))
            return cached;

        var decision = EvaluateRecapGateAi(db, call, plainEvidence);
        RecapDecisionCache[fp] = decision;
        return decision;
    }

    private static bool EvaluateRecapGateAi(AppDatabase db, Activity call, string plainEvidence)
    {
        if (RecapGateOverride != null)
        {
            var ov = RecapGateOverride(plainEvidence);
            if (ov.HasValue) return ov.Value;
        }

        if (db == null)
            return FallbackRecapHeuristic(call, plainEvidence);

        var input = new StringBuilder();
        input.AppendLine($"Activity: {call.Name} ({call.Type?.Code ?? "-"})");
        if (call.Deal != null)
            input.AppendLine($"Deal: {call.Deal.Name} (stage: {StageNames.Of(db, call.Deal)})");
        input.AppendLine();
        input.AppendLine(ActivityUtils.Truncate(plainEvidence, 3500));
        var payload = input.ToString();

        var candidates = new List<PromptSetting>();
        var triage = InboundMailTriage.Setting(db);
        if (triage != null) candidates.Add(triage);
        var summary = PromptLookup.Live(PromptLookup.Resolve(db, DefaultPromptFor.SUMMARY, call.Deal?.Product ?? call.Product));
        if (summary?.AIModel != null && candidates.All(c => c.AIModel.Id != summary.AIModel.Id))
            candidates.Add(summary);

        foreach (var prompt in candidates)
        {
            try
            {
                using (AiCostLedger.Label("Recap Email Gate"))
                {
                    var raw = AiService.Run(db, AiService.ResolveSpec(prompt), RecapGateContract, payload);
                    var parsed = ParseRecapGateVerdict(raw);
                    if (parsed.HasValue)
                    {
                        App.Log.Info($"SmartActivityEngine: recap gate for '{call.Name}' (model={prompt.AIModel?.Name}) -> needsRecapEmail={parsed.Value}");
                        return parsed.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log.Warning($"SmartActivityEngine: recap gate AI failed on '{prompt.Name}' for '{call?.Name}' ({ex.Message}); trying next model.");
            }
        }

        return FallbackRecapHeuristic(call, plainEvidence);
    }

    internal static bool? ParseRecapGateVerdict(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var s = raw.Trim();
        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(s.Substring(start, end - start + 1));
            if (doc.RootElement.TryGetProperty("needsRecapEmail", out var prop)
                && (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
                return prop.GetBoolean();
        }
        catch (Exception) { }
        return null;
    }

    private static bool FallbackRecapHeuristic(Activity call, string plainEvidence)
    {

        if (call?.Type == ActivityType.Meeting)
            return plainEvidence.Length >= 1500;
        return false;
    }

    public static Activity DraftRecapEmailNow(AppDatabase db, Activity call, AppUser actor)
    {
        if (db == null || call == null)
            throw new BusinessException("Aktivita neexistuje.");

        var existing = db.ActivitySet
            .Where(a => a.PreviousActivity == call && a.Type == ActivityType.OutgoingEmail && a.ActivityState != ActivityState.CANCEL)
            .OrderByDescending(a => a.DateCreated)
            .FirstOrDefault();
        if (existing != null)
            return existing;

        var product = ProductFamilyUtils.SelectedProduct(call) ?? call.Deal?.Product ?? call.Product;
        var candidates = Scope.OfTenant(db, call.Tenant ?? call.Deal?.Tenant, db.DefaultActivitySet)
            .Where(da => da.ImplicitStep && !da.Archived && da.Type == ActivityType.OutgoingEmail)
            .ToList()
            .Where(da => StepRunner.IsPlainActivity(da))
            .ToList();

        DefaultActivity template = null;
        if (product != null)
        {
            var lineage = ProductFamilyUtils.Lineage(product);
            template = candidates
                .Where(da => da.Product != null && lineage.Any(p => p.Id == da.Product.Id))
                .OrderBy(da => lineage.FindIndex(p => p.Id == da.Product.Id))
                .FirstOrDefault();
        }
        template ??= candidates.FirstOrDefault(da => da.Product == null) ?? candidates.FirstOrDefault();

        var deal = call.Deal;
        var baseName = template != null ? template.Name : "Call summary email";
        var composedName = ActivityUtils.ComposeActivityName(baseName, deal, call.Contact);

        Activity created;
        if (template != null)
        {
            created = ActivityChain.AddFollowUpActivity(db, call, template, deal, composedName);
            if (actor != null) created.AssignedTo = actor;
        }
        else
        {
            var summary = ActivityEvidence.SummaryOf(db, call) ?? "";
            created = db.ActivitySet.Add(new Activity
            {
                Name = composedName,
                Type = ActivityType.OutgoingEmail,
                AssignedTo = actor ?? ActivityUtils.SafeAssignedTo(call),
                Deal = deal,
                Contact = call.Contact ?? deal?.Contact,
                PreviousActivity = call,
                Product = product,
                PlannedTo = DateTime.Now,
                ActivityState = ActivityState.NEW,
                StepVisibility = StepVisibility.BUSINESS,
                EmailSubject = $"Call summary - {deal?.Name ?? call.Name}",
                Description = summary,
            });
        }
        db.SaveChanges();
        return created;
    }

    public static bool CanDraftRecapEmail(AppDatabase db, Activity call)
    {
        if (db == null || call == null || !CallEvidenceRunner.IsCall(call))
            return false;
        if (ActivityUtils.IsCancelled(call))
            return false;
        var hasContent = !string.IsNullOrWhiteSpace(call.ActivitySummary) || !string.IsNullOrWhiteSpace(call.AudioTranscript);
        if (!hasContent)
            return false;
        return !db.ActivitySet.Any(a => a.PreviousActivity == call
            && a.Type == ActivityType.OutgoingEmail
            && a.ActivityState != ActivityState.CANCEL);
    }

    public static bool HasRecordingProviderFor(AppDatabase db, Activity call)
    {
        if (call == null)
            return false;

        var name = (call.Name ?? "").Trim();
        if (name.IndexOf("Missed call", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Zmeškaný hovor", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Zmeskany hovor", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;

        var tenantId = TenantConfig.TenantIdOf(call);
        if (tenantId == null)
            return false;
        if (db != null)
            TenantConfig.Warm(db);

        if (call.Type == ActivityType.Meeting)
        {
            var fireflies = TenantConfig.RowOf(tenantId, TenantConfig.Fireflies);
            var zoom = TenantConfig.ZoomOf(tenantId);
            return (fireflies.Exists && fireflies.Enabled) || zoom.Enabled;
        }

        if (call.Type == ActivityType.PhoneCall)
        {
            var odorik = TenantConfig.OdorikOf(tenantId);
            var twilio = TenantConfig.TwilioOf(tenantId);
            var fireflies = TenantConfig.RowOf(tenantId, TenantConfig.Fireflies);
            return odorik.Enabled || twilio.Enabled || (fireflies.Exists && fireflies.Enabled);
        }

        return false;
    }

    public static Activity FindReusableOpenCall(AppDatabase db, Deal deal, AppUser caller)
    {
        if (db == null || deal == null)
            return null;

        var minDate = DateTime.Now.AddDays(-7);
        var maxDate = DateTime.Now.AddDays(7);
        var candidates = db.ActivitySet
            .Where(a => a.Deal == deal && a.Type == ActivityType.PhoneCall && a.ActivityState == ActivityState.NEW)
            .ToList()
            .Where(a => string.IsNullOrWhiteSpace(a.VoipCallId)
                && string.IsNullOrWhiteSpace(a.SipInCallId)
                && string.IsNullOrWhiteSpace(a.SipOutCallId)
                && !ActivityEvidence.HasAnyRecording(db, a)
                && (!a.PlannedTo.HasValue || (a.PlannedTo.Value >= minDate && a.PlannedTo.Value <= maxDate)))
            .OrderByDescending(a => caller != null && a.AssignedTo != null && a.AssignedTo.Id == caller.Id)
            .ThenBy(a => Math.Abs(((a.PlannedTo ?? DateTime.Now) - DateTime.Now).TotalHours))
            .ToList();

        return candidates.FirstOrDefault();
    }

    public static bool HasRecentOrOpenDuplicate(AppDatabase db, Deal deal, DefaultActivity template)
    {
        if (db == null || template == null || deal == null)
            return false;

        if (!StepRunner.IsPlainActivity(template))
            return false;

        var since = DateTime.Now.AddHours(-24);
        var q = db.ActivitySet.Where(a => a.Deal == deal && a.DefaultActivity == template && a.ActivityState != ActivityState.CANCEL);

        return q.ToList().Any(a =>
            a.ActivityState == ActivityState.NEW
            || a.ActivityState == ActivityState.AI
            || a.DateCreated >= since);
    }

    private static readonly Regex InviteWrapperPrefix = new Regex(
        @"^(?:(?:poslat|odeslat|zaslat|vytvořit|vytvorit|připravit|pripravit)\s+(?:kalendářovou\s+|kalendarovou\s+)?(?:pozvánku|pozvanku|invite|invitation)\b\s*(?:(?:na|k|ke|pro|for|to)\b|[:\-–])?\s*"
        + @"|(?:vytvořit|vytvorit|založit|zalozit)\s+(?:online\s+)?(?:schůzku|schuzku|meeting)\b\s*(?:(?:na|k|ke|pro)\b|[:\-–])?\s*"
        + @"|(?:naplánovat|naplanovat|domluvit)\s+(?:online\s+)?(?:schůzku|schuzku|meeting|demo|ukázku|ukazku)\b\s*(?:(?:na|k|ke|pro)\b|[:\-–])?\s*"
        + @"|(?:send|create)\s+(?:an?\s+)?(?:calendar\s+|teams\s+|zoom\s+|meet\s+)?(?:invite|invitation)\b\s*(?:(?:for|to)\b|[:\-–])?\s*"
        + @"|(?:schedule|book|set\s+up)\s+(?:an?\s+)?(?:online\s+)?(?:meeting|demo)\b\s*(?:(?:for|on)\b|[:\-–])?\s*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NonMeetingPrepPrefix = new Regex(
        @"^(?:připravit|pripravit|dokončit|dokoncit|upravit|dopracovat|doplnit|ověřit|overit|zkontrolovat|poslat|odeslat|zaslat|napsat|sepsat|vytvořit|vytvorit|nastavit|zjistit|potvrdit|zrušit|zrusit|prepare|finish|update|check|verify|send|write|create|set\s+up|confirm|cancel)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MeetingCuePattern = new Regex(
        @"\b(?:teams|zoom|google\s+meet|schůzk\w*|schuzk\w*|meeting|videohovor\w*|online\s+(?:demo|ukázk\w*|ukazk\w*|schůzk\w*|schuzk\w*)|ukázk\w*\s+prototyp\w*|ukazk\w*\s+prototyp\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CallTaskPrefix = new Regex(
        @"^(?:zavolat|volat|zatelefonovat|zpětně\s+zavolat|zpetne\s+zavolat|call|phone|(?:schedule|book)\s+a\s+(?:phone\s+)?call)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static void NormalizeCommitmentAction(ActionRequest request)
    {
        if (request == null || request.Type != AssistantProtocol.CreateTask || string.IsNullOrWhiteSpace(request.Name))
            return;

        var rawName = request.Name.Trim();
        var wrapper = InviteWrapperPrefix.Match(rawName);
        if (wrapper.Success)
        {
            var stripped = rawName.Substring(wrapper.Length).Trim().TrimStart('-', '–', ':', ' ');
            request.Type = AssistantProtocol.CreateMeeting;
            request.Name = CleanMeetingTitle(stripped, rawName);
            if (string.IsNullOrWhiteSpace(request.Note) && !string.IsNullOrWhiteSpace(request.Text))
                request.Note = request.Text;
            return;
        }

        var isCall = CallTaskPrefix.IsMatch(rawName);
        if (request.HasTime && !isCall && MeetingCuePattern.IsMatch(rawName) && !NonMeetingPrepPrefix.IsMatch(rawName))
        {
            request.Type = AssistantProtocol.CreateMeeting;
            if (string.IsNullOrWhiteSpace(request.Note) && !string.IsNullOrWhiteSpace(request.Text))
                request.Note = request.Text;
            return;
        }

        if (request.Planned.HasValue && isCall)
        {
            request.Type = AssistantProtocol.CreateCall;
            if (string.IsNullOrWhiteSpace(request.Note) && !string.IsNullOrWhiteSpace(request.Text))
                request.Note = request.Text;
        }
    }

    private static string CleanMeetingTitle(string stripped, string fallback)
    {
        if (string.IsNullOrWhiteSpace(stripped))
            return fallback;

        var s = Regex.Replace(stripped, @"^ukázku\b", "Ukázka", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^ukazku\b", "Ukázka", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^schůzku\b", "Meeting", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^schuzku\b", "Meeting", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^prezentaci\b", "Prezentace", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^konzultaci\b", "Konzultace", RegexOptions.IgnoreCase);

        if (s.Length > 0 && char.IsLower(s[0]))
            s = char.ToUpper(s[0], CultureInfo.GetCultureInfo("en-US")) + s.Substring(1);
        return s;
    }

    internal static bool ShouldAutoExecuteCommitment(ActionRequest request, DateTime? now = null)
    {
        if (request == null)
            return false;
        if (request.Type == AssistantProtocol.CreateDeal)
            return false;
        if (!request.Planned.HasValue)
            return false;
        var hasTime = request.HasTime || request.Planned.Value.TimeOfDay != TimeSpan.Zero;
        if (request.Type == AssistantProtocol.CreateMeeting && !hasTime)
            return false;
        if (hasTime && request.Type != AssistantProtocol.CreateTask && request.Planned.Value < (now ?? DateTime.Now))
            return false;
        if (request.Type == AssistantProtocol.Reschedule)
            return true;
        if (request.Type == AssistantProtocol.CreateActivity
            || request.Type == AssistantProtocol.CreateMeeting
            || request.Type == AssistantProtocol.CreateCall
            || request.Type == AssistantProtocol.CreateTask)
        {

            if (!string.IsNullOrWhiteSpace(request.Deal) && request.Deal.Trim().StartsWith("$", StringComparison.Ordinal))
                return false;
            return true;
        }
        return false;
    }

    public static void EnsureMeetingInvitationDrafted(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null || activity.Type != ActivityType.Meeting)
            return;
        if (!string.IsNullOrWhiteSpace(activity.CalendarSubject) && !string.IsNullOrWhiteSpace(activity.CalendarNote))
            return;

        try
        {
            if (InviteDraftOverride != null)
            {
                InviteDraftOverride(db, activity);
                return;
            }

            var drafted = CalendarInvite.Draft(db, activity, overwrite: false);
            if (!string.IsNullOrWhiteSpace(activity.CalendarSubject) || !string.IsNullOrWhiteSpace(activity.CalendarNote))
                db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"SmartActivityEngine: auto-drafted invitation for meeting '{activity.Name}' -> subject='{activity.CalendarSubject}' (ok={drafted.Success}).");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"SmartActivityEngine: could not auto-draft invitation for '{activity.Name}': {ex.Message}");
        }
    }

    public static string RecentEmailsContext(AppDatabase db, Deal deal, int limit = 5)
    {
        if (db == null || deal == null)
            return "";

        var mails = db.ActivitySet
            .Where(a => a.Deal == deal
                && (a.Type == ActivityType.IncomingEmail || a.Type == ActivityType.OutgoingEmail)
                && a.ActivityState != ActivityState.CANCEL)
            .OrderByDescending(a => a.DateCreated)
            .Take(limit)
            .ToList();

        if (mails.Count == 0)
            return "";

        var sb = new StringBuilder("## Recent e-mails on this deal (do not duplicate what e-mail already resolved)\n\n");
        foreach (var m in mails)
        {
            var dir = m.Type == ActivityType.IncomingEmail ? "INBOUND" : "OUTBOUND";
            var when = (m.EmailSentAt ?? m.DateCreated).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var snippet = ActivityUtils.Truncate(ActivityEvidence.PlainText(m.Description ?? "").Trim(), 280);
            sb.Append($"- [{dir} {when}] {m.EmailSubject ?? m.Name}: {snippet}\n");
        }
        return sb.ToString();
    }

    public static IQueryable<ActivityProposal> ProposalsOfCall(AppDatabase db, Activity call)
    {
        if (db == null || call == null)
            return Enumerable.Empty<ActivityProposal>().AsQueryable();

        var stepIds = db.ActivitySet
            .Where(a => a.PreviousActivity == call && a.ActivityState != ActivityState.CANCEL)
            .ToList()
            .Where(a => StepRunner.IsCommitmentsStep(a.DefaultActivity))
            .Select(a => a.Id)
            .ToList();
        stepIds.Add(call.Id);

        return db.ActivityProposalSet
            .Where(p => p.Step != null && stepIds.Contains(p.Step.Id) && p.Status == ProposalStatus.PROPOSED)
            .OrderBy(p => p.Index);
    }

    public static bool HasPendingCallProposals(AppDatabase db, Activity call) =>
        ProposalsOfCall(db, call).Any();

    public static DateTime AddBusinessDays(DateTime start, int businessDays)
    {
        var d = start;
        var remaining = Math.Max(0, businessDays);
        while (remaining > 0)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday)
                remaining--;
        }
        return d;
    }

    public static Activity OnOfferEmailSent(AppDatabase db, Activity emailActivity, GeneratedDocument document)
    {
        if (db == null || emailActivity == null || document == null)
            return null;

        var deal = emailActivity.Deal;
        if (deal == null || deal.DealStage == DealStage._7WON || deal.DealStage == DealStage._9LOST || deal.DealStage == DealStage._8MERGED || deal.Paused)
            return null;

        var now = DateTime.Now;
        var hasFutureStep = db.ActivitySet
            .Where(a => a.Deal == deal && a.Id != emailActivity.Id && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList()
            .Any(a => (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting || a.Type == ActivityType.Task)
                && (!a.PlannedTo.HasValue || a.PlannedTo.Value >= now.AddHours(-2)));

        if (hasFutureStep)
            return null;

        var owner = emailActivity.AssignedTo ?? deal.Owner;
        var docName = !string.IsNullOrWhiteSpace(document.Name) ? document.Name.Trim() : (document.DocumentNumber ?? "nabídce");
        var planned = CallPlanner.PlanFor(owner, AddBusinessDays(now, 3));
        var name = ActivityUtils.ComposeActivityName($"{AutoFollowUpMarker} {docName}", deal, emailActivity.Contact ?? deal.Contact);

        var followUp = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Type = ActivityType.PhoneCall,
            AssignedTo = owner,
            Deal = deal,
            Contact = emailActivity.Contact ?? deal.Contact,
            PreviousActivity = emailActivity,
            Product = emailActivity.Product ?? deal.Product,
            PriceTier = emailActivity.PriceTier ?? deal.PriceTier,
            PlannedTo = planned,
            Duration = 15,
            Source = ActivitySource.Assistant,
            ActivityState = ActivityState.NEW,
            StepVisibility = StepVisibility.BUSINESS,
            Description = $"<p>Automatic follow-up three business days after sending <strong>{System.Net.WebUtility.HtmlEncode(docName)}</strong>. Check whether the customer received the document and has any questions.</p>",
        });
        db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"SmartActivityEngine.OnOfferEmailSent: created follow-up call '{followUp.Name}' for {planned:yyyy-MM-dd HH:mm}.");
        return followUp;
    }

    public static Activity CreateQuickFollowUpCall(AppDatabase db, Activity source, AppUser actor, int businessDays = 3)
    {
        if (db == null || source == null)
            throw new BusinessException("Aktivita neexistuje.");

        var deal = source.Deal;
        var owner = actor ?? source.AssignedTo ?? deal?.Owner;
        var planned = CallPlanner.PlanFor(owner, AddBusinessDays(DateTime.Now, businessDays));
        var baseName = "Follow-up hovor";
        var name = ActivityUtils.ComposeActivityName(baseName, deal, source.Contact ?? deal?.Contact);

        var created = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Type = ActivityType.PhoneCall,
            AssignedTo = owner,
            Deal = deal,
            Contact = source.Contact ?? deal?.Contact,
            PreviousActivity = source,
            Product = source.Product ?? deal?.Product,
            PriceTier = source.PriceTier ?? deal?.PriceTier,
            PlannedTo = planned,
            Duration = 15,
            Source = ActivitySource.Manual,
            ActivityState = ActivityState.NEW,
            StepVisibility = StepVisibility.BUSINESS,
        });
        db.SaveChanges();
        return created;
    }

    public static bool NeedsQuickFollowUp(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null || activity.Deal == null)
            return false;
        var deal = activity.Deal;
        if (deal.DealStage == DealStage._7WON || deal.DealStage == DealStage._9LOST || deal.DealStage == DealStage._8MERGED || deal.Paused)
            return false;
        if (activity.ActivityState == ActivityState.NEW || activity.ActivityState == ActivityState.AI || activity.ActivityState == ActivityState.CANCEL)
            return false;

        var now = DateTime.Now;
        return !db.ActivitySet
            .Where(a => a.Deal == deal && a.Id != activity.Id && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList()
            .Any(a => a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting || a.Type == ActivityType.Task);
    }

    public static int OnCustomerReplied(AppDatabase db, Activity incomingEmail)
    {
        if (db == null || incomingEmail == null || incomingEmail.Type != ActivityType.IncomingEmail)
            return 0;
        if (incomingEmail.Deal == null)
            return 0;

        return CancelStaleFollowUpAttempts(db, incomingEmail.Deal, incomingEmail.Id, includeAutoDocFollowUp: true, reason: "customer replied by e-mail");
    }

    public static int OnCustomerBooked(AppDatabase db, Activity bookedMeeting)
    {
        if (db == null || bookedMeeting == null)
            return 0;

        EnsureMeetingInvitationDrafted(db, bookedMeeting);

        if (bookedMeeting.Deal == null)
            return 0;

        return CancelStaleFollowUpAttempts(db, bookedMeeting.Deal, bookedMeeting.Id, includeAutoDocFollowUp: true, reason: "customer booked a meeting");
    }

    internal static bool IsStaleRetryActivityName(string name, bool includeAutoDocFollowUp)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var n = name.Trim();
        if (n.IndexOf("Nedovoláno", StringComparison.OrdinalIgnoreCase) >= 0
            || n.IndexOf("Nedovolano", StringComparison.OrdinalIgnoreCase) >= 0
            || n.IndexOf("Bez kontaktu", StringComparison.OrdinalIgnoreCase) >= 0
            || n.IndexOf("0 Screening", StringComparison.OrdinalIgnoreCase) >= 0
            || n.IndexOf("Ghosting", StringComparison.OrdinalIgnoreCase) >= 0
            || Regex.IsMatch(n, @"[–-]\s*\d+\.\s*pokus", RegexOptions.IgnoreCase))
            return true;

        if (includeAutoDocFollowUp && n.StartsWith(AutoFollowUpMarker, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static int CancelStaleFollowUpAttempts(AppDatabase db, Deal deal, Guid exceptId, bool includeAutoDocFollowUp, string reason)
    {
        using var run = deal.Tenant != null ? TenantRun.Enter(deal.Tenant) : null;

        var open = TenantMatch.Activities(db)
            .Where(a => a.Deal == deal && a.Id != exceptId
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList()
            .Where(a => a.Type != ActivityType.Meeting && IsStaleRetryActivityName(a.Name, includeAutoDocFollowUp))
            .ToList();

        var closed = 0;
        foreach (var a in open)
        {
            if (a.CanChangeState(ActivityState.CANCEL))
            {
                a.ActivityState = ActivityState.CANCEL;
                closed++;
            }
        }
        if (closed > 0)
        {
            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"SmartActivityEngine: auto-cancelled {closed} stale follow-up attempt(s) on '{deal.Name}' ({reason}).");
        }
        return closed;
    }

    public sealed class TemplateStats
    {
        public int Total;
        public int Done;
        public int Canceled;
        public int CancelPct => Total == 0 ? 0 : (int)Math.Round(100.0 * Canceled / Total);
        public bool IsNoisy => Total >= 10 && CancelPct > 50;
    }

    private static readonly ConditionalWeakTable<AppDatabase, Dictionary<Guid, TemplateStats>> StatsCache = new();

    private static Dictionary<Guid, TemplateStats> StatsMap(AppDatabase db)
    {
        if (db == null)
            return new Dictionary<Guid, TemplateStats>();

        return StatsCache.GetValue(db, d =>
        {
            var since = DateTime.Now.AddDays(-90);
            var map = new Dictionary<Guid, TemplateStats>();
            var rows = d.ActivitySet
                .Where(a => a.DefaultActivity != null && a.DateCreated >= since)
                .Select(a => new { TemplateId = a.DefaultActivity.Id, State = a.ActivityState })
                .ToList();

            foreach (var r in rows)
            {
                if (!map.TryGetValue(r.TemplateId, out var s))
                    map[r.TemplateId] = s = new TemplateStats();
                s.Total++;
                if (r.State == ActivityState.CANCEL) s.Canceled++;
                else if (r.State == ActivityState.CLOSE || r.State == ActivityState.NEXT
                    || r.State == ActivityState.STAY || r.State == ActivityState.SEND
                    || r.State == ActivityState.WON) s.Done++;
            }
            return map;
        });
    }

    public static TemplateStats Stats90d(AppDatabase db, Guid templateId)
    {
        if (db == null || templateId == Guid.Empty)
            return new TemplateStats();
        return StatsMap(db).TryGetValue(templateId, out var s) ? s : new TemplateStats();
    }

    public static TemplateStats Stats90d(AppDatabase db, DefaultActivity template) =>
        template == null ? new TemplateStats() : Stats90d(db, template.Id);

    public static string TemplateHealthLabel(AppDatabase db, Guid templateId)
    {
        var s = Stats90d(db, templateId);
        if (s.Total == 0)
            return "";
        return FormatHealthLabel(s);
    }

    public static string TemplateHealthLabel(AppDatabase db, DefaultActivity template) =>
        template == null ? "" : TemplateHealthLabel(db, template.Id);

    public static string FormatHealthLabel(int total, int canceled)
    {
        if (total <= 0) return "";
        var cancelPct = (int)Math.Round(canceled * 100.0 / total);
        var warn = total >= 5 && canceled * 2 > total ? " ⚠" : "";
        return $"{total} total · {cancelPct}% canceled{warn}";
    }

    internal static string FormatHealthLabel(TemplateStats s) =>
        s == null ? "" : FormatHealthLabel(s.Total, s.Canceled);

    public static bool IsNoisyTemplate(AppDatabase db, Guid templateId, bool archived) =>
        templateId != Guid.Empty && !archived && Stats90d(db, templateId).IsNoisy;

    public static bool IsNoisyTemplate(AppDatabase db, DefaultActivity template) =>
        template != null && IsNoisyTemplate(db, template.Id, template.Archived);
}
