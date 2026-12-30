namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

public static class StepRunner
{

    internal static Action<string> LogDebug = m => App.Log.Debug(m);
    internal static Action<string> LogInfo = m => App.Log.Info(m);
    internal static Action<string> LogWarning = m => App.Log.Warning(m);
    internal static Action<string, Exception> LogError = (m, e) => App.Log.Error(m, e);

    public enum StepOutcome
    {

        NotAStep,
        Completed,
        Waiting,

        Skipped,

        Failed,

        RetryLater,
    }

    public sealed class StepResult
    {
        public StepOutcome Outcome { get; private set; }
        public string Message { get; private set; }

        public bool Handled => Outcome != StepOutcome.NotAStep;

        private static StepResult Of(StepOutcome o, string m) =>
            new StepResult { Outcome = o, Message = m ?? "" };

        public static StepResult NotAStep(string m = null) => Of(StepOutcome.NotAStep, m);
        public static StepResult Completed(string m = null) => Of(StepOutcome.Completed, m);
        public static StepResult Waiting(string m) => Of(StepOutcome.Waiting, m);
        public static StepResult Skipped(string m) => Of(StepOutcome.Skipped, m);
        public static StepResult Failed(string m) => Of(StepOutcome.Failed, m);
        public static StepResult RetryLater(string m) => Of(StepOutcome.RetryLater, m);

        public override string ToString() => $"{Outcome}: {Message}";
    }

    public static bool RunStep(AppDatabase db, Activity activity) => Run(db, activity).Handled;

    public static StepResult Run(AppDatabase db, Activity activity, bool force = false)
    {
        using (Texts.For(activity?.Tenant))
            return RunInScope(db, activity, force);
    }

    private static StepResult RunInScope(AppDatabase db, Activity activity, bool force)
    {
        if (activity == null)
            return StepResult.NotAStep(App.Translations.Engine.StepActivityMissing);

        var da = activity?.DefaultActivity;

        if (IsPlainActivity(da))
            return StepResult.NotAStep(App.Translations.Engine.StepNoOperation);

        if (ActivityUtils.IsCancelled(activity))
        {
            LogDebug($"StepRunner: '{activity.Name}' is cancelled, step {Describe(da)} will not run.");
            return StepResult.Skipped(App.Translations.Engine.ActivityCancelled);
        }

        lock (StepGate(activity))
        {

            RefreshStepRow(db, activity);

            var op = da.StepOperation;

            if (!IsSystemStep(activity, da) && !AiOwnership.IsOpen(activity.ActivityState))
            {
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') is {activity.ActivityState?.Code}, not NEW — "
                    + "the AI does not touch an activity that is no longer open.");
                return StepResult.Skipped(App.Translations.Engine.ActivityNew);
            }

            if (IsRetiredOperation(da))
            {
                var why = $"Operation {op?.Code} is retired — the call carries its own transcript and summary.";
                activity.WaitingForPreviousActivity = false;
                activity.ErrorMessage = "";
                if (activity.ActivityState != ActivityState.CANCEL && activity.CanChangeState(ActivityState.CANCEL))
                    activity.ActivityState = ActivityState.CANCEL;
                db.SaveChangesWithoutEventPropagation();
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') cancelled — {why}");
                return StepResult.Skipped(why);
            }

            if (!IsRunnable(op))
                return NotRunnable(activity, da, op);

            var configError = ConfigurationError(da);
            if (configError != null)
            {
                activity.WaitingForPreviousActivity = false;
                activity.ErrorMessage = configError;
                db.SaveChanges();
                LogError($"StepRunner: {Describe(da)} ('{activity.Name}') — {configError}", null);
                return StepResult.Failed(configError);
            }

            if (RequiresDeal(da) && activity.Deal == null)
            {
                var why = "The step writes to the deal and the activity has no deal, "
                        + "so there is nothing for it to do.";
                activity.WaitingForPreviousActivity = false;
                activity.ErrorMessage = "";
                if (activity.CanChangeState(ActivityState.CANCEL))
                    activity.ActivityState = ActivityState.CANCEL;
                db.SaveChanges();
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') cancelled — {why}");
                return StepResult.Skipped(why);
            }

            if (op == StepOperation.DOCUMENT_FILL)
            {
                try { return DocumentFill.RunStep(db, activity, da, force); }
                catch (Exception ex)
                {
                    activity.WaitingForPreviousActivity = true;
                    activity.ErrorMessage = Texts.Format(App.Translations.Engine.StepFailed, ex.Message);
                    db.SaveChanges();
                    LogError($"StepRunner: {Describe(da)} ('{activity.Name}') could not create its document", ex);
                    return StepResult.Failed(ex.Message);
                }
            }

            if (op == StepOperation.API_CALL)
            {
                var api = ApiStepRunner.Run(db, activity, da);
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') API call {api.Outcome}: {api.Message}");
                switch (api.Outcome)
                {
                    case StepOutcome.Completed: return StepResult.Completed(api.Message);
                    case StepOutcome.Skipped: return StepResult.Skipped(api.Message);
                    case StepOutcome.RetryLater: return StepResult.RetryLater(api.Message);
                    default: return StepResult.Failed(api.Message);
                }
            }

            var resolved = ResolveInput(db, activity, da);

            if (resolved.Status == StepInputStatus.Unsupported)
            {
                activity.WaitingForPreviousActivity = false;
                activity.ErrorMessage = resolved.Reason;
                db.SaveChanges();
                LogError($"StepRunner: {Describe(da)} ('{activity.Name}') — {resolved.Reason}", null);
                return StepResult.Failed(resolved.Reason);
            }

            if (resolved.Status == StepInputStatus.NoInput)
            {
                activity.WaitingForPreviousActivity = false;
                activity.ErrorMessage = $"{ActivityStatus.NoticeMarker} {resolved.Reason}";
                db.SaveChangesWithoutEventPropagation();
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') skipped — {resolved.Reason}");
                return StepResult.Skipped(resolved.Reason);
            }

            if (resolved.Status == StepInputStatus.Waiting)
            {
                activity.WaitingForPreviousActivity = true;
                activity.ErrorMessage = resolved.Reason;
                db.SaveChanges();
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') is waiting for input — {resolved.Reason}");
                return StepResult.Waiting(resolved.Reason);
            }

            var input = resolved.Value;
            var fingerprint = Fingerprint(op?.Code, resolved.FingerprintBasis ?? input);

            if (!force && CanSkipUnchanged(activity, op) && StepFingerprintOf(activity) == fingerprint)
            {
                LogInfo($"StepRunner: {Describe(da)} ('{activity.Name}') — input unchanged "
                    + "and output already produced, skipping. Manual regeneration uses force.");
                return StepResult.Skipped(App.Translations.Engine.InputUnchanged);
            }

            try
            {

                PendingFingerprint = fingerprint;
                StampedThisRun = null;

                if (IsWriteOperation(op)) RunWrite(db, activity, da, input);
                else if (op == StepOperation.PROPAGATE_DEAL_DESCRIPTION) RunPropagateDealDescription(db, activity, da, input);
                else if (op == StepOperation.AI_COMMITMENTS) RunCommitments(db, activity, da, input);
                else throw new BusinessException(Texts.Format(App.Translations.Engine.OperationSupportedCode, op?.Code));
            }
            catch (Exception ex)
            {

                activity.WaitingForPreviousActivity = true;
                activity.ErrorMessage = ActivityRecovery.AiFailureMessage(ex, Texts.Format(App.Translations.Engine.StepFailed, ex.Message));
                db.SaveChanges();
                LogError($"StepRunner: {Describe(da)} ('{activity.Name}') selhal", ex);
                return StepResult.Failed(ex.Message);
            }
            finally
            {
                PendingFingerprint = null;
            }

            var effective = StampedThisRun ?? fingerprint;
            StampedThisRun = null;

            if (StepFingerprintOf(activity) != effective)
                RememberFingerprint(db, activity, effective);

            return StepResult.Completed($"{op.Code} done.");
        }
    }

    private static void RefreshStepRow(AppDatabase db, Activity activity)
    {
        try
        {
            var fresh = db.ActivitySet.FirstOrDefault(a => a.Id == activity.Id);
            if (fresh == null || ReferenceEquals(fresh, activity))
                return;

            var summaryDiffers = (fresh.ActivitySummary ?? "") != (activity.ActivitySummary ?? "");
            var payloadDiffers = (fresh.ApiPayload ?? "") != (activity.ApiPayload ?? "");
            if (!summaryDiffers && !payloadDiffers)
                return;

            activity.ActivitySummary = fresh.ActivitySummary;
            activity.ApiPayload = fresh.ApiPayload;
            activity.ErrorMessage = fresh.ErrorMessage;
            activity.WaitingForPreviousActivity = fresh.WaitingForPreviousActivity;
            LogInfo($"StepRunner: '{activity.Name}' refreshed from the database before the skip check — "
                + "another run finished while this command was waiting for the step gate.");
        }
        catch (Exception ex)
        {
            LogWarning($"StepRunner: could not refresh '{activity?.Name}' before running ({ex.Message}); using the caller's copy.");
        }
    }

    private static bool CanSkipUnchanged(Activity activity, StepOperation op) =>
        !string.IsNullOrWhiteSpace(activity.ActivitySummary);

    internal static string Fingerprint(string operationCode, string input)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes($"{operationCode}|{input ?? ""}"));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    internal static string StepFingerprintOf(Activity step)
    {
        var payload = step?.ApiPayload;
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("step", out var isStep) || !isStep.GetBoolean())
                return null;
            return doc.RootElement.TryGetProperty("fp", out var fp) ? fp.GetString() : null;
        }
        catch
        {

            return null;
        }
    }

    [ThreadStatic]
    private static string PendingFingerprint;

    private static string StampedThisRun;

    private static void StampFingerprint(Activity activity, string fingerprint)
    {
        activity.ApiPayload = System.Text.Json.JsonSerializer.Serialize(
            new { v = 1, step = true, fp = fingerprint ?? "" });
    }

    private static void RememberFingerprint(AppDatabase db, Activity activity, string fingerprint)
    {
        StampFingerprint(activity, fingerprint);

        db.SaveChangesWithoutEventPropagation();
    }

    private static void RunWrite(AppDatabase db, Activity activity, DefaultActivity da, string input)
    {

        if (da?.StepOperation == StepOperation.AI_ASSESSMENT)
        {
            var call = activity.PreviousActivity;
            var shortTranscript = (input ?? "").Length < ActivityChain.ThinEvidenceChars && !ActivityEvidence.IsSalesNotes(input);
            if (CallEvidenceRunner.IsShortOrUnheldCall(call) || shortTranscript)
            {
                WriteOutput(db, activity, da, HtmlUtils.AsActivityDocument(activity,
                    "<p>AI review skipped for a short or missed call.</p>"));
                return;
            }
        }

        var prompt = PromptLookup.Live(da.OutputPrompt);

        if (prompt == null || string.IsNullOrWhiteSpace(prompt.Prompt))
            throw new BusinessException(Texts.Format(App.Translations.Engine.StepHasOperationButOutput, da.StepOperation?.Code));

        var raw = ActivityAi.RunPromptTracked(db, activity, prompt, input,
            ActivityEvidence.EvidenceNoticeForText(db, input));

        if (string.IsNullOrWhiteSpace(raw))
            throw new BusinessException(App.Translations.Engine.ModelReturnedEmptyResponse);

        WriteOutput(db, activity, da, HtmlUtils.AsActivityDocument(activity, HtmlUtils.EnsureHtml(raw)));
    }

    public static bool IsRetiredOperation(DefaultActivity da) =>
        !IsPlainActivity(da)
        && (da.StepOperation == StepOperation.DELETE1
            || (da.StepOperation == StepOperation.API_CALL && string.IsNullOrWhiteSpace(da.ApiUrl)));

    private static string ReadAttachmentText(AppDatabase db, Attachment attachment, Product product)
    {
        if (attachment == null || !DocumentReader.CanRead(attachment.Name))
            return null;

        try
        {
            return DocumentReader.Text(db, attachment, product);
        }
        catch (Exception ex)
        {
            LogWarning($"StepRunner: failed to read attachment content '{attachment.Name}' ({ex.Message}).");
            return null;
        }
    }

    internal static Func<Activity, Jetveo.Runtime.Api.Documents.IDocumentRevision> RevisionResolver =
        DefaultRevisionResolver;

    internal static Jetveo.Runtime.Api.Documents.IDocumentRevision DefaultRevisionResolver(Activity a)
    {
        try
        {
            return a?.AudioRecording?.HasAnyRevision() == true ? a.AudioRecording.GetLatestRevision() : null;
        }
        catch (Exception ex)
        {
            LogWarning($"StepRunner: failed to read the recording revision of activity '{a?.Name}' ({ex.Message}).");
            return null;
        }
    }

    private static void RunPropagateDealDescription(AppDatabase db, Activity activity, DefaultActivity da, string input)
    {
        if (activity.Deal == null)
            throw new BusinessException(App.Translations.Engine.StepPropagatesDealDescriptionBut);

        var prompt = PromptLookup.Live(da?.OutputPrompt);
        string text;

        if (prompt == null || string.IsNullOrWhiteSpace(prompt?.Prompt))
        {
            DealUtils.GenerateDescriptionFromActivities(db, activity.Deal);
            text = activity.Deal.Description ?? "";
        }
        else
        {
            var raw = ActivityAi.RunAiTracked(db, activity, () => AiService.Run(db, prompt, input));
            if (string.IsNullOrWhiteSpace(raw))
                throw new BusinessException(App.Translations.Engine.ModelReturnedEmptyResponse);
            text = HtmlUtils.NormalizeAiHtml(raw);
            activity.Deal.Description = text;
        }

        WriteOutput(db, activity, da, text);
    }

    internal static (int Pending, int AutoCreated, string Message, bool HadErrors) ExecuteCommitmentsCore(
        AppDatabase db, Activity call, Activity proposalHost, PromptSetting prompt, string input)
    {
        var deal = proposalHost?.Deal ?? call?.Deal
            ?? throw new BusinessException(App.Translations.Engine.CommitmentsStepHasDealWork);

        var proposeCtx = ActivityProposals.ContextFor(db, proposalHost, null, proposeOnly: true);
        var liveCtx = ActivityProposals.ContextFor(db, proposalHost, null, proposeOnly: false);
        if (liveCtx != null)
            liveCtx.Automatic = true;
        var product = ProductFamilyUtils.SelectedProduct(call) ?? deal.Product;
        var aiInput = CommitmentsInput(db, call, deal, product, proposeCtx.Catalog, input);

        var notice = ActivityEvidence.EvidenceNoticeForText(db, input);
        var suffix = AssistantProtocol.CommitmentsInstructions + (string.IsNullOrWhiteSpace(notice) ? "" : "\n\n" + notice);
        var raw = ActivityAi.RunPromptTracked(db, proposalHost, prompt, aiInput, suffix, "the call commitments");
        var reply = AssistantProtocol.Parse(raw, AssistantProtocol.MaxCommitmentActions);

        int pending;
        int autoCreated;
        string text;
        using (Texts.For(proposalHost.Tenant ?? call.Tenant))
        {

            var outcomes = new List<AssistantActions.ActionOutcome>();
            foreach (var action in reply.Actions)
            {
                SmartActivityEngine.NormalizeCommitmentAction(action);

                var actionCtx = liveCtx != null && SmartActivityEngine.ShouldAutoExecuteCommitment(action)
                        && !ActivityProposals.IsDecided(db, proposalHost, action)
                    ? liveCtx
                    : proposeCtx;
                AssistantActions.ExecuteOne(actionCtx, action, outcomes);
            }

            autoCreated = outcomes.Count(o => o.Created != null || o.CreatedDeal != null);

            pending = ActivityProposals.Record(db, proposalHost, outcomes);

            var markdown = new StringBuilder((reply.Message ?? "").Trim());
            if (reply.Rejected.Count > 0)
                markdown.Append("\n\n**").Append(App.Translations.Chat.NotUnderstood).Append(":**\n")
                    .Append(string.Join("\n", reply.Rejected.Select(r => "- " + r)));
            if (reply.Truncated)
                markdown.Append("\n\n*").Append(App.Translations.Steps.CommitmentsCutOff).Append('*');

            text = markdown.ToString().Trim();
            if (text.Length == 0)
                text = App.Translations.Steps.NoCommitment;
        }

        return (pending, autoCreated, text, reply.Rejected.Count > 0 || reply.Truncated);
    }

    private static void RunCommitments(AppDatabase db, Activity step, DefaultActivity da, string input)
    {
        var prompt = PromptLookup.Live(da.OutputPrompt);
        if (prompt == null || string.IsNullOrWhiteSpace(prompt.Prompt))
            throw new BusinessException(Texts.Format(App.Translations.Engine.StepHasOperationButOutput, da.StepOperation?.Code));

        var call = step.PreviousActivity
            ?? throw new BusinessException(App.Translations.Engine.CommitmentsStepHasCallBefore);
        var deal = step.Deal ?? call.Deal
            ?? throw new BusinessException(App.Translations.Engine.CommitmentsStepHasDealWork);

        if ((input ?? "").Length < ActivityChain.ThinEvidenceChars && !ActivityEvidence.IsSalesNotes(input))
        {
            ActivityProposals.Record(db, step, Array.Empty<AssistantActions.ActionOutcome>());
            WriteOutput(db, step, da, HtmlUtils.AsActivityDocument(step,
                "<p>" + Texts.In(step.Tenant, () => App.Translations.Steps.CommitmentsTooShort) + "</p>"),
                applyAutoComplete: false);
            CloseIfOpen(db, step);
            return;
        }

        var result = ExecuteCommitmentsCore(db, call, step, prompt, input);

        WriteOutput(db, step, da, HtmlUtils.AsActivityDocument(step, HtmlUtils.EnsureHtml(result.Message)), applyAutoComplete: false);

        if (result.Pending == 0 && !result.HadErrors)
            CloseIfOpen(db, step);
    }

    private static void CloseIfOpen(AppDatabase db, Activity step)
    {

        AiOwnership.Release(db, step, "the step closes itself", save: false);
        if (step.ActivityState == ActivityState.NEW && step.CanChangeState(ActivityState.CLOSE))
        {
            step.ActivityState = ActivityState.CLOSE;
            db.SaveChanges();
        }
    }

    internal static string CommitmentsInput(AppDatabase db, Activity call, Deal deal, Product product,
        IReadOnlyList<ProductKnowledge.CatalogEntry> catalog, string evidence)
    {
        const string separator = "\n\n----------------------------------------\n\n";
        var now = DateTime.Now;
        var sb = new StringBuilder("## Call commitments input\n\n");
        sb.Append("Today: ").Append(now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture))
          .Append(" (").Append(now.ToString("dddd", System.Globalization.CultureInfo.GetCultureInfo("en-US"))).Append(")\n");
        sb.Append("Call: ").Append(call.Name).Append(" — ").Append(call?.Type?.Code ?? "-");
        if (call.PlannedTo.HasValue)
            sb.Append(", held ").Append(call.PlannedTo.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(", outcome ").Append(call?.ActivityState?.Code ?? "-");
        sb.Append(", sales rep ").Append(ActivityUtils.SafeAssignedTo(call)?.Name ?? "-").Append('\n');
        sb.Append("Deal: ").Append(deal.Name).Append(", product ").Append(product?.Name ?? "-")
          .Append(", stage ").Append(deal?.DealStage == null ? "-" : StageNames.Of(null, deal)).Append('\n');

        var summary = ActivityEvidence.SummaryOf(db, call);
        if (!string.IsNullOrWhiteSpace(summary))
            sb.Append(separator).Append("## Call summary\n\n").Append(ActivityEvidence.PlainText(summary));

        var assessment = ActivityEvidence.AssessmentOf(db, call);
        if (!string.IsNullOrWhiteSpace(assessment))
            sb.Append(separator).Append("## Call assessment\n\n").Append(ActivityEvidence.PlainText(assessment));

        sb.Append(separator).Append(ProductKnowledge.FollowUpsSection(db, call));
        sb.Append(separator).Append(ProductKnowledge.OpenActivitiesSection(db, deal));
        var recentMails = SmartActivityEngine.RecentEmailsContext(db, deal);
        if (!string.IsNullOrWhiteSpace(recentMails))
            sb.Append(separator).Append(recentMails);
        sb.Append(separator).Append(ProductKnowledge.ProductsSection(db, deal));
        sb.Append(separator).Append(ProductKnowledge.CatalogSection(catalog));
        sb.Append(separator).Append(ProductKnowledge.DocumentTemplatesSection(db, product, catalog, deal.Tenant));
        sb.Append(separator).Append(ProductKnowledge.UsersSection(db));
        sb.Append(separator).Append("## Record of the call (transcript or the rep's notes)\n\n").Append(evidence ?? "");
        return sb.ToString();
    }

    private static void WriteOutput(AppDatabase db, Activity activity, DefaultActivity da, string output,
        bool applyAutoComplete = true)
    {
        activity.ActivitySummary = output;
        activity.WaitingForPreviousActivity = false;
        activity.ErrorMessage = "";

        if (PendingFingerprint != null)
        {
            StampFingerprint(activity, PendingFingerprint);
            StampedThisRun = PendingFingerprint;
            PendingFingerprint = null;
        }

        ConfigStampUtils.StampWritten(db, activity);
        AiOwnership.Release(db, activity, $"{da?.StepOperation?.Code ?? "step"} output written", save: false);

        var shouldClose = da != null && (da.AutoComplete
            || da.StepOperation == StepOperation.AI_ASSESSMENT
            || da.StepOperation == StepOperation.PROPAGATE_DEAL_DESCRIPTION
            || da.StepOperation == StepOperation.DOCUMENT_FILL);

        if (applyAutoComplete && shouldClose
            && activity.ActivityState != ActivityState.CLOSE)
            activity.ActivityState = ActivityState.CLOSE;

        db.SaveChanges();
    }

    public static bool IsAssessmentStep(DefaultActivity da) =>
        !IsPlainActivity(da) && da.StepOperation == StepOperation.AI_ASSESSMENT;

    internal static bool HasProcessScript(DefaultActivity own) =>
        own != null && !string.IsNullOrWhiteSpace(own.Description);

    internal static bool IsWriteOperation(StepOperation op) =>
        op == StepOperation.AI_WRITE || op == StepOperation.AI_ASSESSMENT;

    internal static bool IsRunnable(StepOperation op) =>
        IsWriteOperation(op)
        || op == StepOperation.DOCUMENT_FILL
        || op == StepOperation.PROPAGATE_DEAL_DESCRIPTION
        || op == StepOperation.AI_COMMITMENTS
        || op == StepOperation.API_CALL;

    private static bool IsImplicitOutcome(ActivityState state) =>
        state == ActivityState.NEXT || state == ActivityState.STAY || state == ActivityState.CLOSE
        || state == ActivityState.WON || state == ActivityState.LOST;

    public static bool AnyImplicitCandidate(AppDatabase db, Activity activity) =>
        ImplicitSteps(db, activity, null, ignoreProduct: true).Count > 0;

    public static List<DefaultActivity> ImplicitSteps(AppDatabase db, Activity activity, Product selectedProduct, bool ignoreProduct = false)
    {
        var result = new List<DefaultActivity>();
        if (activity?.Type == null || !IsImplicitOutcome(activity.ActivityState))
            return result;

        var own = activity?.DefaultActivity;

        var evidence = ReadPreviousOutput(db, activity);
        var hasEvidence = !string.IsNullOrWhiteSpace(evidence);

        string customerEmail = null;

        var candidates = ImplicitCandidates(db);

        foreach (var da in candidates)
        {
            if (!ImplicitStepMatches(da, activity, own, selectedProduct, ignoreProduct))
                continue;

            if (IsRetiredOperation(da))
                continue;

            if (IsCommitmentsStep(da))
            {
                LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped: commitments run directly on the call (no separate task).");
                continue;
            }

            if (VoipApi.IsClickToCall(activity))
            {
                LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — the activity is "
                    + "an ad-hoc click-to-call, not a configured process step.");
                continue;
            }

            if (IsAssessmentStep(da) && !HasProcessScript(own))
            {
                LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — the activity is not a "
                    + $"scripted process step (template '{own?.Name ?? "-"}' has no script); an ad-hoc call is not assessed.");
                continue;
            }

            if (da.StepInputSource == StepInputSource.PREVIOUS_OUTPUT && !hasEvidence)
            {
                LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' is not created yet — "
                    + "its input (the activity output) does not exist; the transcript will create it.");
                continue;
            }

            if (RequiresDeal(da) && activity.Deal == null)
            {
                LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — the activity has no deal to describe.");
                continue;
            }

            if (RequiresDeal(da) && string.IsNullOrWhiteSpace(ActivityEvidence.SummaryOf(db, activity)))
            {
                LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' is not created yet — "
                    + "the call has no summary; the summary run will create it.");
                continue;
            }

            if (IsCustomerEmailStep(da))
            {

                if (Transcription.IsNoConversation(activity.AudioTranscript))
                {
                    LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped - the call had no conversation.");
                    continue;
                }

                var hasSummary = !string.IsNullOrWhiteSpace(ActivityEvidence.SummaryOf(db, activity));
                if (!hasSummary && (hasEvidence || activity.Type == ActivityType.PhoneCall))
                {
                    LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' is not created yet — "
                        + "the call has no summary; the summary run will create it.");
                    continue;
                }

                customerEmail ??= CustomerEmailAfter(db, activity, own, da);
                if (customerEmail != null)
                {
                    LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — the call already has "
                        + $"an e-mail to the customer ({customerEmail}).");
                    continue;
                }

                if (!ignoreProduct && !SmartActivityEngine.ShouldDraftRecapEmail(db, activity, evidence))
                {
                    LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — recap gate determined no customer recap e-mail is needed.");
                    continue;
                }
            }

            result.Add(da);
        }

        if (!ignoreProduct && selectedProduct != null && result.Count > 1)
        {
            var line = ProductFamilyUtils.Lineage(selectedProduct);
            int Depth(DefaultActivity da) => da?.Product == null ? -1 : line.FindIndex(p => p.Id == da.Product.Id);
            var nearest = result
                .Where(da => Depth(da) >= 0)
                .GroupBy(RoleKey)
                .ToDictionary(g => g.Key, g => g.Min(Depth));
            result.RemoveAll(da => Depth(da) >= 0 && Depth(da) > nearest[RoleKey(da)]);

            var ownedRoles = result.Where(da => da.Product != null && IsPlainActivity(da)).Select(RoleKey).ToHashSet();
            result.RemoveAll(da => da.Product == null && IsPlainActivity(da) && ownedRoles.Contains(RoleKey(da)));
        }

        return OrderedForTheRep(result);
    }

    internal static List<DefaultActivity> OrderedForTheRep(List<DefaultActivity> steps) =>
        (steps ?? new List<DefaultActivity>())
            .Select((da, i) => (da, i))
            .OrderBy(x => IsCustomerEmailStep(x.da) ? 1 : 0)
            .ThenBy(x => x.i)
            .Select(x => x.da)
            .ToList();

    private static string RoleKey(DefaultActivity da) =>
        IsPlainActivity(da) ? "plain:" + (da?.Type?.Code ?? "") : da.StepOperation?.Code ?? "";

    internal static bool IsCustomerEmailStep(DefaultActivity da) =>
        da != null && IsPlainActivity(da) && da.Type == ActivityType.OutgoingEmail;

    internal static string CustomerEmailAfter(AppDatabase db, Activity activity, DefaultActivity own, DefaultActivity candidate)
    {
        var rule = own?.ActivityRules?.FirstOrDefault(r => r.ActivityState == activity.ActivityState);
        var byRule = rule?.NextActivities?.FirstOrDefault(n => n != null && !n.Archived
            && n.Id != candidate.Id && n.Type == ActivityType.OutgoingEmail);
        if (byRule != null)
            return $"rule '{own.Name}' [{activity.ActivityState?.Code}] creates '{byRule.Name}'";

        var existing = db.ActivitySet
            .Where(a => a.PreviousActivity == activity && a.Type == ActivityType.OutgoingEmail
                && a.ActivityState != ActivityState.CANCEL)
            .ToList()
            .FirstOrDefault(a => a.DefaultActivity == null || a.DefaultActivity.Id != candidate.Id);
        return existing == null ? null : $"'{existing.Name}' exists";
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase,
        List<DefaultActivity>> ImplicitCandidatesMemo = new();

    private static List<DefaultActivity> ImplicitCandidates(AppDatabase db) =>
        ImplicitCandidatesMemo.GetValue(db,
            d => d.DefaultActivitySet.Where(da => da.ImplicitStep && !da.Archived).ToList());

    internal static bool RequiresDeal(DefaultActivity da) =>
        !IsPlainActivity(da)
        && (da.StepOperation == StepOperation.PROPAGATE_DEAL_DESCRIPTION || da.StepOperation == StepOperation.AI_COMMITMENTS
            || da.StepOperation == StepOperation.API_CALL);

    public static bool IsCommitmentsStep(DefaultActivity da) =>
        !IsPlainActivity(da) && da.StepOperation == StepOperation.AI_COMMITMENTS;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> WarnedEmptyAfterType
        = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();

    private static bool ImplicitStepMatches(DefaultActivity da, Activity activity, DefaultActivity own, Product selectedProduct, bool ignoreProduct)
    {
        var afterTypes = da.ImplicitAfterType;
        if (afterTypes == null || afterTypes.Count == 0)
        {

            if (WarnedEmptyAfterType.TryAdd(da.Id, 0))
                LogWarning($"ImplicitSteps: template '{da.Name}' has Implicit Step but an empty Implicit After Type — it will never be created.");
            return false;
        }

        if (!afterTypes.Any(t => t?.Id == activity.Type.Id))
            return false;

        if (own != null && da.Id == own.Id)
            return false;

        if (own != null && !IsPlainActivity(own))
            return false;

        if (!ignoreProduct)
        {
            var stepProduct = da?.Product;
            if (stepProduct != null)
            {

                if (selectedProduct == null)
                {
                    LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — the template belongs to product "
                        + $"'{stepProduct.Name}' and the activity has no product (no deal product to match).");
                    return false;
                }
                if (stepProduct.Id != selectedProduct.Id
                    && stepProduct.Id != ProductFamilyUtils.Root(selectedProduct)?.Id)
                {
                    LogDebug($"ImplicitSteps: '{da.Name}' after '{activity.Name}' skipped — the template belongs to product "
                        + $"'{stepProduct.Name}', the activity is on '{selectedProduct.Name}' "
                        + $"(root '{ProductFamilyUtils.Root(selectedProduct)?.Name ?? "-"}'); neither the same product nor its parent.");
                    return false;
                }
            }
        }

        return true;
    }

    private const int MaxChainWalk = 32;

    internal static Activity RootOf(Activity step)
    {
        var current = step;

        for (var i = 0; i < MaxChainWalk && current != null; i++)
        {
            var previous = current.PreviousActivity;
            if (previous == null)
                return current == step ? null : current;

            if (IsPlainActivity(previous?.DefaultActivity))
                return previous;

            current = previous;
        }

        return null;
    }

    private sealed class OperationRule
    {
        public StepInputSource[] Inputs;
        public bool PromptRequired;
    }

    private static readonly Dictionary<string, OperationRule> Allowed = new Dictionary<string, OperationRule>
    {
        ["AI_WRITE"] = new OperationRule
        {
            Inputs = new[] { StepInputSource.NONE, StepInputSource.PREVIOUS_OUTPUT, StepInputSource.ATTACHMENTS, StepInputSource.DEAL_EVIDENCE },
            PromptRequired = true,
        },
        ["AI_ASSESSMENT"] = new OperationRule
        {
            Inputs = new[] { StepInputSource.PREVIOUS_OUTPUT },
            PromptRequired = true,
        },
        ["DOCUMENT_FILL"] = new OperationRule
        {
            Inputs = new[] { StepInputSource.NONE, StepInputSource.PREVIOUS_OUTPUT, StepInputSource.ATTACHMENTS, StepInputSource.DEAL_EVIDENCE },
            PromptRequired = false,
        },
        ["AI_COMMITMENTS"] = new OperationRule
        {
            Inputs = new[] { StepInputSource.PREVIOUS_OUTPUT },
            PromptRequired = true,
        },
        ["PROPAGATE_DEAL_DESCRIPTION"] = new OperationRule
        {
            Inputs = new[] { StepInputSource.NONE, StepInputSource.PREVIOUS_OUTPUT, StepInputSource.DEAL_EVIDENCE },
            PromptRequired = false,
        },
        ["API_CALL"] = new OperationRule
        {
            Inputs = new[] { StepInputSource.NONE },
            PromptRequired = false,
        },
    };

    internal static string ConfigurationError(DefaultActivity da)
    {
        if (IsPlainActivity(da))
            return null;

        var op = da.StepOperation;
        var source = da.StepInputSource ?? StepInputSource.NONE;

        if (IsRetiredOperation(da))
            return $"Operation {op.Code} is retired — the call carries its own transcript and summary. "
                + "Archive this template.";

        if (op?.Code == null || !Allowed.TryGetValue(op.Code, out var rule))
            return $"Operation '{op?.Code ?? "-"}' is not supported by the code.";

        if (!rule.Inputs.Any(allowed => allowed.Id == source.Id))
            return source == StepInputSource.DELETE2
                ? $"Operation {op.Code} cannot process a recording — a recording is transcribed onto the call itself."
                : $"Operation {op.Code} cannot read the input source '{source.Code}' — allowed: "
                    + string.Join(", ", rule.Inputs.Select(allowed => allowed.Code)) + ".";

        if (rule.PromptRequired)
        {
            var prompt = PromptLookup.Live(da?.OutputPrompt);
            if (prompt == null || string.IsNullOrWhiteSpace(prompt?.Prompt))
                return $"Operation {op.Code} needs an Output prompt with text — without it nothing would run.";
        }

        if (op == StepOperation.DOCUMENT_FILL)
        {
            var template = da?.DocumentTemplate;
            if (template == null)
                return "Document fill needs a pinned Document template — the step has none.";
            if (template.Archived)
                return $"Document fill points at the archived template '{template.Name}' — pin a live one.";
        }

        if (op == StepOperation.AI_COMMITMENTS && da.AutoComplete)
            return "AI commitments must not auto-complete — the step closes itself when it found nothing, otherwise "
                + "closing it is the sales rep's review of what it proposed.";

        if (op == StepOperation.API_CALL)
            return ApiStepRunner.ConfigurationError(da);

        return null;
    }

    internal static DocumentType FindTypeByName(AppDatabase db, string name) =>
        db.DocumentTypeSet.ToList()
            .FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    public static bool IsSignable(GeneratedDocument document)
    {
        var template = document?.DocumentTemplate;
        return template == null || template.Signable;
    }

    internal static GeneratedDocument FindExistingDocument(AppDatabase db, Activity owner) =>
        owner.GeneratedDocument ?? db.GeneratedDocumentSet.FirstOrDefault(o => o.Activity == owner);

    internal static bool IsDocumentLocked(GeneratedDocument document) => DocumentFlow.IsLocked(document);

    internal static string DescribeLock(GeneratedDocument document) =>
        document.SignatureDate.HasValue || document.DocumentStatus == DocumentStatus.SIGNED
            ? "signed"
            : "already issued (SENT)";

    private static readonly System.Text.RegularExpressions.Regex LeftoverMetricToken =
        new System.Text.RegularExpressions.Regex(@"\{\{metric_[a-z0-9_]+\}\}",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex LeftoverMetricRow =
        new System.Text.RegularExpressions.Regex(@"<tr\b[^>]*>(?:(?!</tr\s*>).)*?\{\{metric_[a-z0-9_]+\}\}(?:(?!</tr\s*>).)*?</tr\s*>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline
            | System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string ClearLeftoverMetricTokens(string html, string what)
    {
        if (string.IsNullOrEmpty(html) || !LeftoverMetricToken.IsMatch(html))
            return html;

        var rows = LeftoverMetricRow.Matches(html).Count;
        if (rows > 0)
        {
            LogWarning($"StepRunner: the model left {rows} metric table rows unfilled on '{what}', "
                + "deleting them whole; the table will be shorter by those rows.");
            html = LeftoverMetricRow.Replace(html, string.Empty);
        }

        var rest = LeftoverMetricToken.Matches(html).Count;
        if (rest > 0)
        {
            LogWarning($"StepRunner: {rest} metric tokens left outside the table on '{what}', "
                + "replacing them with a dash.");
            html = LeftoverMetricToken.Replace(html, "&ndash;");
        }

        return html;
    }

    internal static Func<GeneratedDocument, string, byte[]> DocumentPdfRenderer = (document, body) =>
    {
        var html = AppTemplates.Documents.DocumentTemplate.Render(new TemplateObject.DocumentTemplate
        {
            Document = document,
            Body = body,
            ForPdf = true,
        });
        return ToolRunner.HtmlToPdf(html);
    };

    internal static string StripFillMarks(string html)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("bc-fill"))
            return html;

        return System.Text.RegularExpressions.Regex.Replace(html,
            @"<span class=""bc-fill""\s*>(.*?)</span\s*>", "$1",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
    }

    internal static bool TryIssueDocumentPdf(GeneratedDocument document, string bodyOverride = null,
        string fileSuffix = "", AppDatabase db = null)
    {
        if (document == null)
            return false;

        try
        {

            var bytes = DocumentPdfRenderer(document,
                StripFillMarks(DocumentFlow.RenderDocumentBody(document, bodyOverride)));
            if (bytes == null || bytes.Length == 0)
                throw new BusinessException(App.Translations.Engine.RendererReturnedEmptyPdf);

            var fileName = $"{document.DocumentNumber}{fileSuffix}.pdf";
            document.PDF.AddRevision(fileName, bytes);
            document.PdfStamp = DocumentFlow.StampOf(document);
            LogInfo($"StepRunner: issued PDF '{fileName}' ({bytes.Length} B).");

            if (db != null)
                DocumentFlow.AttachIssuedPdf(db, document, fileName, bytes);

            return true;
        }
        catch (Exception ex)
        {
            LogWarning($"StepRunner: failed to issue the PDF of document '{document.DocumentNumber}' ({ex.Message}). "
                + "The document itself is unaffected; the PDF can be generated later by the Generate PDF button or by signing.");
            return false;
        }
    }

    internal static string NextDocumentNumber(AppDatabase db, string prefix, Tenant tenant = null)
    {
        prefix = prefix ?? "";

        if (tenant != null && NumberSeriesService.Find(db, tenant, NumberSeriesService.Document) != null)
            return NumberSeriesService.Next(db, tenant, NumberSeriesService.Document, () => prefix);

        var documents = Scope.OfTenant(db, tenant, db.GeneratedDocumentSet);

        var used = documents
            .Where(o => o.DocumentNumber != null && o.DocumentNumber != "")
            .Select(o => o.DocumentNumber)
            .ToList()
            .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var highest = 0;
        foreach (var number in used)
        {
            if (int.TryParse(number.Substring(prefix.Length), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var sequence)
                && sequence > highest)
                highest = sequence;
        }

        for (var i = highest + 1; i <= highest + 1000; i++)
        {
            var candidate = prefix + i.ToString("D4");
            if (!used.Contains(candidate))
                return candidate;
        }

        throw new BusinessException(Texts.Format(App.Translations.Engine.FailedAssignDocumentNumberPrefix, prefix));
    }

    internal enum StepInputStatus { Ready, Waiting, Unsupported, NoInput }

    internal sealed class StepInput
    {
        public StepInputStatus Status;
        public string Value = "";
        public string Reason;

        public string FingerprintBasis;

        public static StepInput Ready(string value, string fingerprintBasis = null) =>
            new StepInput { Status = StepInputStatus.Ready, Value = value ?? "", FingerprintBasis = fingerprintBasis };

        public static StepInput Waiting(string reason) =>
            new StepInput { Status = StepInputStatus.Waiting, Reason = reason };

        public static StepInput Unsupported(string reason) =>
            new StepInput { Status = StepInputStatus.Unsupported, Reason = reason };

        public static StepInput NoInput(string reason) =>
            new StepInput { Status = StepInputStatus.NoInput, Reason = reason };
    }

    internal static StepInput ResolveInput(AppDatabase db, Activity activity, DefaultActivity da,
        StepInputSource sourceOverride = null, bool probe = false)
    {
        var source = sourceOverride ?? da?.StepInputSource;

        if (source == null || source == StepInputSource.NONE)
            return StepInput.Ready("");

        if (source == StepInputSource.PREVIOUS_OUTPUT)
        {

            var prev = activity.PreviousActivity;
            if (prev == null)
            {
                return StepInput.NoInput(App.Translations.Steps.NoInputSkipped);
            }

            if (ActivityUtils.IsCancelled(prev))
                return StepInput.Waiting(Texts.Format(App.Translations.Steps.PreviousCancelled, prev.Name));

            var value = ReadPreviousOutput(db, prev);
            if (string.IsNullOrWhiteSpace(value))
                return StepInput.Waiting(Texts.Format(App.Translations.Steps.PreviousNoOutput, prev.Name));

            if (probe)
                return StepInput.Ready("");

            if (IsAssessmentStep(da))
            {
                var sb = new StringBuilder();

                var script = prev?.Description;
                if (!string.IsNullOrWhiteSpace(script))
                    sb.Append("Sales script the rep followed (interactive fields rendered with the captured values):\n")
                      .Append(WidgetGuard.Summarize(script)).Append("\n\n");

                if (!string.IsNullOrWhiteSpace(prev.ApiPayload))
                    sb.Append("Numbers captured on the call (JSON):\n")
                      .Append(prev.ApiPayload).Append("\n\n");

                sb.Append("Transcript / evidence of the activity:\n").Append(value);

                return StepInput.Ready(sb.ToString(), fingerprintBasis: value);
            }

            return StepInput.Ready(value);
        }

        if (source == StepInputSource.DELETE2)
            return StepInput.Unsupported("A step cannot read a recording — a recording is transcribed onto the call itself.");

        if (source == StepInputSource.ATTACHMENTS)
        {

            var files = db.AttachmentSet.Where(a => a.Activity == activity).ToList();
            if (files.Count == 0)
            {
                var attachmentSource = RootOf(activity) ?? activity.PreviousActivity;
                if (attachmentSource != null)
                    files = db.AttachmentSet.Where(a => a.Activity == attachmentSource).ToList();
            }
            if (files.Count == 0)
                return StepInput.Waiting(App.Translations.Steps.NoAttachments);

            if (probe)
                return StepInput.Ready("");

            return StepInput.Ready(AttachmentsText(db, files, activity.Deal?.Product));
        }

        if (source == StepInputSource.DEAL_EVIDENCE)
        {

            if (activity.Deal == null)
                return StepInput.Waiting(App.Translations.Steps.NoDealForEvidence);

            if (probe)
                return StepInput.Ready("");

            var evidence = DealUtils.BuildDealEvidence(db, activity.Deal, out var evidenceBasis);
            return StepInput.Ready(evidence, evidenceBasis);
        }

        return StepInput.Unsupported($"The step has an unknown input source '{source.Code}'.");
    }

    internal static string AttachmentsText(AppDatabase db, List<Attachment> files, Product product)
    {
        var sb = new StringBuilder();
        foreach (var f in files)
        {
            sb.AppendLine($"Attachment: {f.Name}");
            if (!string.IsNullOrWhiteSpace(f.Description))
                sb.AppendLine(f.Description);

            var text = ReadAttachmentText(db, f, product);
            if (text != null)
            {
                sb.AppendLine("Obsah:");
                sb.AppendLine(text);
            }
            else if (DocumentReader.CanRead(f.Name))
                sb.AppendLine(DocumentReader.EmptyReason(f.Name));
            else
            {
                sb.AppendLine(DocumentReader.UnreadableReason(f.Name));
                LogWarning($"StepRunner: the text of attachment '{f.Name}' cannot be read (format without a reader) - the step sees only its name and description.");
            }

            sb.AppendLine();
        }
        return sb.ToString();
    }

    internal static string ReadPreviousOutput(AppDatabase db, Activity prev)
    {
        var prevDa = prev?.DefaultActivity;

        var isCall = prev.Type == ActivityType.PhoneCall || prev.Type == ActivityType.Meeting;
        if (isCall && IsPlainActivity(prevDa))
            return ActivityEvidence.CallEvidence(db, prev);

        if (prev.Type == ActivityType.IncomingEmail && IsPlainActivity(prevDa))
            return string.IsNullOrWhiteSpace(prev.Description) ? prev.ActivitySummary : prev.Description;

        return prev.ActivitySummary;
    }

    internal static string LiveWaitReason(AppDatabase db, Activity activity)
    {
        var da = activity?.DefaultActivity;

        if (IsPlainActivity(da) || ActivityUtils.IsCancelled(activity))
            return null;

        try
        {

            if (da.StepOperation == StepOperation.DOCUMENT_FILL)
                return null;

            var resolved = ResolveInput(db, activity, da, probe: true);
            return resolved.Status == StepInputStatus.Waiting ? resolved.Reason : null;
        }
        catch (Exception ex)
        {
            LogError($"StepRunner.LiveWaitReason ('{activity?.Name}') failed", ex);
            return null;
        }
    }

    internal static StepInput PreviewInput(AppDatabase db, Activity activity)
    {
        var da = activity?.DefaultActivity;
        if (IsPlainActivity(da))
            return StepInput.Unsupported("Not a step — the activity has no step input; a call's evidence is its AudioTranscript and ActivitySummary.");
        if (ActivityUtils.IsCancelled(activity))
            return StepInput.Unsupported("The activity is cancelled; the step will not run.");

        return ResolveInput(db, activity, da);
    }

    public static bool IsPlainActivity(DefaultActivity da) =>
        da == null
        || da.StepOperation == null
        || da.StepOperation == StepOperation.NONE;

    private static readonly Dictionary<Guid, object> GateByActivity = new Dictionary<Guid, object>();

    internal static object GateOf(Activity activity) => StepGate(activity);

    private static object StepGate(Activity activity)
    {
        lock (GateByActivity)
        {
            if (!GateByActivity.TryGetValue(activity.Id, out var gate))
            {
                gate = new object();
                GateByActivity[activity.Id] = gate;
            }
            return gate;
        }
    }

    public static bool IsMergedFillStep(DefaultActivity da) =>
        !IsPlainActivity(da)
        && da.StepOperation == StepOperation.DOCUMENT_FILL
        && PromptLookup.Live(da?.InputPrompt) != null;

    public static bool IsDocumentStep(DefaultActivity da) =>
        !IsPlainActivity(da) && da.StepOperation == StepOperation.DOCUMENT_FILL;

    internal static bool IsSystemStep(Activity activity, DefaultActivity da) =>
        (activity?.StepVisibility ?? da?.StepVisibility) == StepVisibility.SYSTEM;

    internal static bool HasStepOutput(Activity activity) =>
        !string.IsNullOrWhiteSpace(activity?.ActivitySummary);

    internal static string BriefOf(Activity activity, DefaultActivity da)
    {
        var text = activity?.Description;
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return string.Equals(BriefFingerprintBasis(text), BriefFingerprintBasis(da?.Description), StringComparison.Ordinal)
            ? null : text;
    }

    private static readonly System.Text.RegularExpressions.Regex Tag =
        new System.Text.RegularExpressions.Regex("<[^>]*>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex Whitespace =
        new System.Text.RegularExpressions.Regex(@"\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string BriefFingerprintBasis(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";
        var text = System.Net.WebUtility.HtmlDecode(Tag.Replace(html, " "));
        return Whitespace.Replace(text, " ").Trim();
    }

    private static StepResult NotRunnable(Activity activity, DefaultActivity da, StepOperation op)
    {
        var reason = Texts.Format(App.Translations.Engine.OperationSupportedCode, op?.Code);
        LogError($"StepRunner: unknown operation '{op?.Code}' on step {Describe(da)} "
            + $"('{activity.Name}'). The code does not support this operation — the step did not run.", null);
        return StepResult.Failed(reason);
    }

    private static string Describe(DefaultActivity da) =>
        da == null
            ? "(no template)"
            : $"'{da.Name}' [{da.StepOperation?.Code ?? "-"}/{da.StepInputSource?.Code ?? "-"}]";
}
