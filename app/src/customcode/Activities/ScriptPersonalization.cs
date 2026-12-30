namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ScriptPersonalization
{

    internal const string PersonalizeOutputContract =
@"OUTPUT FORMAT — STRICT.
Return ONLY the rewritten document body HTML, starting at the FIRST element of the provided template.
No preamble, no commentary, no explanation, no code fences.
Do NOT output any <style>, <link>, <meta>, <head> or <title> — styling is handled separately and re-attached in code.
Do NOT output any inline style=""..."" attribute, and do not keep one that is present in the template:
an inline style overrides the product stylesheet and breaks the document.
Preserve EVERY CSS class name, tag and structural element from the template; change only the human-readable content.

ECHO CLASSES — any class name beginning with ""echo-"" (for example ""echo-uk1_workflow"") is wiring: the rep
types a value once into an interactive block, and the block writes that value into every element carrying
the matching echo- class. Reproduce every echo- class exactly as written, on the same element, spelled
identically. You MAY rewrite the text inside such an element, but dropping or renaming the class silently
disconnects it.

INTERACTIVE BLOCK MARKERS — reproduce, never rewrite.
The template may contain markers of the form [[JVWIDGET_1]], [[JVWIDGET_2]] and so on. Each one stands
for an interactive block (a calculator the rep fills in during the call) that is re-attached in code.
Copy every marker into your output EXACTLY as written, exactly once, on its own line, in the same place
in the document. Never translate it, never renumber it, never wrap it in extra markup, never write a
marker that was not in the input, and never delete one — not even when you shorten, merge or rewrite the
section around it. The text and the figures inside such a block are not in the input for you to edit.
A missing marker deletes a working tool from the rep's script.";

    public enum RegenerateMode
    {

        None,

        Improve,

        FromTemplate,
    }

    internal static PromptSetting ResolveDescriptionPrompt(AppDatabase db, Activity activity)
    {
        var own = PromptLookup.Live(activity?.DefaultActivity?.InputPrompt);
        if (own != null && !string.IsNullOrWhiteSpace(own.Prompt))
            return own;

        return FindDefaultDescriptionPrompt(db, activity);
    }

    internal static PromptSetting FindDefaultDescriptionPrompt(AppDatabase db, Activity activity)
        => PromptLookup.ResolveFor(db, activity);

    public static string DescribeRegenerate(AppDatabase db, Activity activity, bool fromTemplate,
        Activity sourceActivity = null, bool wholeDeal = false, DefaultActivity template = null)
    {
        if (activity == null)
            return App.Translations.Regenerate.SelectActivity;

        var da = (fromTemplate ? template : null) ?? activity.DefaultActivity;
        if (fromTemplate && da == null)
            return App.Translations.Activities.ChooseTemplate;
        var templateLine = fromTemplate && da != activity.DefaultActivity
            ? (activity.DefaultActivity == null
                ? Texts.Format(App.Translations.Regenerate.TemplateBecomes, da.Name)
                : Texts.Format(App.Translations.Regenerate.TemplateReplaces, da.Name, activity.DefaultActivity.Name))
            : null;

        if (StepRunner.IsDocumentStep(da))
            return (templateLine == null ? "" : templateLine + "\n") + App.Translations.Documents.RegenerateInfo;

        var own = PromptLookup.Live(da?.InputPrompt);
        string promptLine;
        if (own != null && !string.IsNullOrWhiteSpace(own.Prompt))
        {
            promptLine = Texts.Format(App.Translations.Regenerate.PromptOwn, own.Name);
        }
        else
        {
            var fallback = FindDefaultDescriptionPrompt(db, activity);
            var kind = activity.Type == ActivityType.OutgoingEmail ? App.Translations.Regenerate.KindEmails : App.Translations.Regenerate.KindDescriptions;
            promptLine = fallback == null
                ? App.Translations.Regenerate.PromptNone
                : Texts.Format(App.Translations.Regenerate.PromptDefault, fallback.Name, kind, fallback?.Product == null ? App.Translations.Regenerate.Global : Texts.Format(App.Translations.Regenerate.ProductOf, fallback.Product.Name));
        }

        var baseline = ActivityEvidence.GetDescriptionBaseline(activity);
        var changed = string.IsNullOrWhiteSpace(baseline)
            ? App.Translations.Regenerate.ChangedUnknown
            : string.Equals(WidgetGuard.StripWidgets(activity.Description ?? ""), WidgetGuard.StripWidgets(baseline), StringComparison.Ordinal)
                ? App.Translations.Regenerate.No : App.Translations.Regenerate.Yes;
        var values = WidgetGuard.ReadInputValues(activity.Description ?? "").Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
        var hasTemplate = !string.IsNullOrWhiteSpace(da?.Description);

        var modeLine = fromTemplate
            ? (hasTemplate
                ? App.Translations.Regenerate.ModeTemplate
                : App.Translations.Regenerate.ModeTemplateEmpty)
            : App.Translations.Regenerate.ModeImprove;

        var lines = new List<string> { promptLine, modeLine, SourceLine(db, activity, sourceActivity, wholeDeal) };
        if (templateLine != null)
            lines.Insert(0, templateLine);

        if (fromTemplate && hasTemplate)
        {
            var reference = string.IsNullOrWhiteSpace(baseline)
                ? RenderPlainDescription(activity, da.Description, activity.Contact ?? activity.Deal?.Contact)
                : baseline;
            var extra = ActivityEvidence.CountBlocksNotIn(activity.Description, reference);
            if (extra > 0)
                lines.Add(Texts.Format(App.Translations.Regenerate.Warning, extra,
                    string.IsNullOrWhiteSpace(baseline) ? App.Translations.Regenerate.WarnTemplate : App.Translations.Regenerate.WarnLastVersion,
                    string.IsNullOrWhiteSpace(baseline) ? App.Translations.Regenerate.WarnNoSnapshot : App.Translations.Regenerate.WarnKept));
        }

        lines.Add(Texts.Format(App.Translations.Regenerate.ChangedLine, changed, values));
        return string.Join("\n", lines);
    }

    public static IQueryable<Activity> SourceActivityOptions(AppDatabase db, Activity activity)
    {
        var deal = activity?.Deal;
        if (deal == null)
            return db.ActivitySet.Where(a => false);

        return VisibilityScope.WithoutSystemSteps(db.ActivitySet
            .Where(a => a != activity
                && a.ActivityState != ActivityState.CANCEL
                && a.Deal == deal));
    }

    private static string SourceLine(AppDatabase db, Activity activity, Activity sourceActivity, bool wholeDeal)
    {
        var source = sourceActivity ?? ResolveScriptSource(db, activity, activity.PreviousActivity);
        var line = source == null
            ? App.Translations.Regenerate.SourceNone
            : Texts.Format(App.Translations.Regenerate.Source, source.Name) + " " + (sourceActivity == null ? App.Translations.Regenerate.SourceAuto : App.Translations.Regenerate.SourceChosen);
        return line + (wholeDeal ? " " + App.Translations.Regenerate.WholeDeal : ".");
    }

    public static string RegenerateDescription(AppDatabase db, Activity activity, bool fromTemplate, string note,
        Activity sourceActivity = null, bool wholeDeal = false, DefaultActivity template = null)
    {
        if (activity == null)
            throw new BusinessException(App.Translations.Activities.NoActivitySelected);
        if (activity.ActivityState == ActivityState.AI)
            throw new BusinessException(App.Translations.Activities.AiStillPreparing);
        if (activity.ActivityState != ActivityState.NEW)
            throw new BusinessException(App.Translations.Activities.OnlyNewRegenerated);

        if (fromTemplate)
        {
            var chosen = template ?? activity.DefaultActivity;
            if (chosen == null)
                throw new BusinessException(App.Translations.Activities.ChooseTemplate);
            if (chosen != activity.DefaultActivity)
            {
                App.Log.Info($"Regenerate: '{activity.Name}' takes the template '{chosen.Name}'"
                    + (activity.DefaultActivity == null ? "." : $" instead of '{activity.DefaultActivity.Name}'."));
                activity.DefaultActivity = chosen;
                db.SaveChangesWithoutEventPropagation();
            }
        }

        if (StepRunner.IsDocumentStep(activity.DefaultActivity))
            return RegenerateDocument(db, activity, note);

        if (sourceActivity != null)
        {
            if (sourceActivity == activity)
                throw new BusinessException(App.Translations.Activities.SourceIsSelf);
            if (ActivityUtils.IsCancelled(sourceActivity))
                throw new BusinessException(Texts.Format(App.Translations.Activities.SourceCancelled, sourceActivity.Name));
            if (activity.Deal == null || sourceActivity.Deal != activity.Deal)
                throw new BusinessException(Texts.Format(App.Translations.Activities.SourceOtherDeal, sourceActivity.Name));
        }
        if (wholeDeal && activity.Deal == null)
            throw new BusinessException(App.Translations.Activities.NoDealHistory);

        var mode = fromTemplate ? RegenerateMode.FromTemplate : RegenerateMode.Improve;
        var done = AiEnrichActivityDescription(db, activity, note, mode, sourceActivity, wholeDeal);

        if (done)
            ErpProjects.QueueAfterBrief(db, activity);
        return done
            ? (fromTemplate ? "The description was regenerated from the step template." : "The description was rewritten by the model.")
            : "The description was not changed — see the status of the activity and the log.";
    }

    private static string RegenerateDocument(AppDatabase db, Activity activity, string note)
    {
        var document = StepRunner.FindExistingDocument(db, activity);
        if (document == null)
        {
            if (EngineQueue.EnqueueStep(db, activity, force: true) == null)
                throw new BusinessException(App.Translations.Activities.DocumentNotQueued);
            return App.Translations.Activities.DocumentRegenerating;
        }
        var refusal = DocumentFill.Regenerate(db, document, note);
        if (refusal != null)
            throw new BusinessException(refusal);
        return App.Translations.Activities.DocumentRegenerating;
    }

    internal static (List<Activity> Unchanged, List<Activity> Edited) OpenActivitiesOf(AppDatabase db, DefaultActivity da)
    {
        var unchanged = new List<Activity>();
        var edited = new List<Activity>();
        if (da == null)
            return (unchanged, edited);

        var open = db.ActivitySet
            .Where(a => a.DefaultActivity == da && a.ActivityState == ActivityState.NEW)
            .ToList();

        foreach (var a in open)
        {
            var baseline = ActivityEvidence.GetDescriptionBaseline(a);
            var isUnchanged = string.IsNullOrWhiteSpace(a.Description)
                || (!string.IsNullOrWhiteSpace(baseline)
                    && string.Equals(WidgetGuard.StripWidgets(a.Description), WidgetGuard.StripWidgets(baseline), StringComparison.Ordinal));
            (isUnchanged ? unchanged : edited).Add(a);
        }

        return (unchanged, edited);
    }

    public static string DescribeTemplateRegeneration(AppDatabase db, DefaultActivity da)
    {
        if (da == null)
            return "Select a template.";

        var (unchanged, edited) = OpenActivitiesOf(db, da);
        return $"Open (New) activities from this template: {unchanged.Count + edited.Count} — "
            + $"{unchanged.Count} unchanged since their last AI run (regenerated), "
            + $"{edited.Count} edited by the rep (regenerated only with 'Include activities the rep edited'; their additions are carried over). "
            + "Each regenerated activity is one model call.";
    }

    public static string RegenerateActivitiesFromTemplate(AppDatabase db, DefaultActivity da, bool includeEdited)
    {
        if (da == null)
            throw new BusinessException(App.Translations.Activities.NoTemplateSelected);
        if (string.IsNullOrWhiteSpace(da.Description))
            throw new BusinessException(App.Translations.Activities.TemplateNoText);

        var (unchanged, edited) = OpenActivitiesOf(db, da);
        var targets = includeEdited ? unchanged.Concat(edited).ToList() : unchanged;
        int done = 0, failed = 0;

        foreach (var activity in targets)
        {
            try
            {
                if (AiEnrichActivityDescription(db, activity, null, RegenerateMode.FromTemplate)) done++;
                else failed++;
            }
            catch (Exception ex)
            {
                failed++;
                App.Log.Error($"RegenerateActivitiesFromTemplate: '{activity.Name}' failed", ex);
            }
        }

        return $"Regenerated {done} of {targets.Count} open activities from '{da.Name}'"
            + (failed > 0 ? $", {failed} failed (see the log)" : "")
            + (includeEdited ? "" : $"; {edited.Count} edited by the rep were left alone")
            + ".";
    }

    public static bool AiEnrichActivityDescription(AppDatabase db, Activity activity, string note = null,
        RegenerateMode mode = RegenerateMode.None, Activity sourceActivity = null, bool wholeDeal = false)
        => Enrich(db, activity, note, mode, sourceActivity, wholeDeal) == EnrichOutcome.Written;

    internal enum EnrichOutcome { Written, NothingToWrite, Parked, Failed }

    internal static EnrichOutcome Enrich(AppDatabase db, Activity activity, string note = null,
        RegenerateMode mode = RegenerateMode.None, Activity sourceActivity = null, bool wholeDeal = false)
    {
        App.Log.Debug($"AiEnrichActivityDescription", activity);
        if (activity == null)
            return EnrichOutcome.NothingToWrite;

        if (ActivityUtils.SkipBecauseCancelled(activity, "AiEnrichActivityDescription"))
            return EnrichOutcome.NothingToWrite;

        var setting = ResolveDescriptionPrompt(db, activity);
        var prev = activity.PreviousActivity;
        bool hasNote = !string.IsNullOrWhiteSpace(note);

        bool force = hasNote || mode != RegenerateMode.None;

        if (!force && ActivityStatus.IsFinished(activity.ActivityState))
        {
            if (activity.WaitingForPreviousActivity)
            {
                activity.WaitingForPreviousActivity = false;
                db.SaveChanges();
            }
            App.Log.Debug($"AiEnrichActivityDescription: '{activity.Name}' is already finished ({activity.ActivityState}), skipping.");
            return EnrichOutcome.NothingToWrite;
        }

        prev = sourceActivity ?? ResolveScriptSource(db, activity, prev);

        if (!force && prev != null && ActivityStatus.IsAwaitingEvaluation(db, prev))
        {
            activity.WaitingForPreviousActivity = true;
            App.Log.Info($"AiEnrichActivityDescription: '{activity.Name}' waits for '{prev.Name}' to be evaluated "
                + "(its transcript and summary are not there yet) - parked until then.");
            db.SaveChanges();
            return EnrichOutcome.Parked;
        }

        if (!force && prev != null && sourceActivity == null && ActivityStatus.IsAwaitingAssessment(db, prev))
        {
            activity.WaitingForPreviousActivity = true;
            App.Log.Info($"AiEnrichActivityDescription: '{activity.Name}' waits for the assessment of '{prev.Name}' "
                + $"(at most {ActivityStatus.AssessmentWaitMinutes} min) - parked until then.");
            db.SaveChanges();
            return EnrichOutcome.Parked;
        }

        bool prevReady = prev != null && (sourceActivity != null || ActivityStatus.IsEvaluationComplete(db, prev));
        bool hasInquiryNote = HasInquiryNote(activity.Deal);

        if (prev != null && ActivityEvidence.HasCallEvidence(db, prev))
            NextMeetingDate.ApplyAgreedNextMeetingDate(db, activity, prev);

        var carriesDocument = activity.Type == ActivityType.OutgoingEmail && activity.GeneratedDocument != null && DocumentFlow.IsPublished(activity.GeneratedDocument);
        if (!force && !hasInquiryNote && !prevReady && !carriesDocument)
        {
            var waits = WaitsForRepOnSource(db, prev);
            if (activity.WaitingForPreviousActivity != waits)
            {
                activity.WaitingForPreviousActivity = waits;
                db.SaveChanges();
            }
            if (waits)
            {
                App.Log.Info($"AiEnrichActivityDescription: '{activity.Name}' - '{prev.Name}' has no summary and no "
                    + "recording is on its way; parked until the rep adds the recording or writes the summary.");
                return EnrichOutcome.Parked;
            }

            AiOwnership.Release(db, activity, "nothing to personalize from - the template stands");
            return EnrichOutcome.NothingToWrite;
        }

        var document = LatestUsableDocument(db, activity.Deal, "AiEnrichActivityDescription");

        if (document == null && !force)
        {
            var pendingOffer = DocumentFlow.FindBlockingDocument(db, activity);

            if (pendingOffer != null)
            {
                activity.WaitingForPreviousActivity = true;
                db.SaveChanges();
                App.Log.Info($"AiEnrichActivityDescription: deferring '{activity.Name}' — '{pendingOffer}' has no finished document yet. It will be re-personalized once the offer is generated.");
                return EnrichOutcome.Parked;
            }
        }

        var templateSource = activity?.DefaultActivity;
        string template;
        if (mode == RegenerateMode.FromTemplate)
        {
            template = templateSource?.Description ?? "";
            if (string.IsNullOrWhiteSpace(template))
                throw new BusinessException(App.Translations.Activities.ActivityTemplateNoText);

            var hasSnapshot = !string.IsNullOrWhiteSpace(ActivityEvidence.GetDescriptionBaseline(activity));
            var additions = hasSnapshot ? ActivityEvidence.ExtractRepAdditions(activity, out _) : null;

            var values = WidgetGuard.ReadInputValues(activity.Description ?? "");
            if (values.Count > 0)
                template = WidgetGuard.OverwriteInputValues(template, values);

            if (!string.IsNullOrWhiteSpace(additions))
                note = (string.IsNullOrWhiteSpace(note) ? "" : note + "\n\n")
                    + "The rep's own additions to the previous version of this text — keep them:\n" + additions;
        }
        else
        {
            template = string.IsNullOrWhiteSpace(activity.Description)
                ? (templateSource?.Description ?? "")
                : activity.Description;
        }

        var isEmail = activity.Type == ActivityType.OutgoingEmail;
        var signature = isEmail ? ActivityIntake.SignatureFor(db, activity) : "";
        var emailContract = "";
        if (isEmail)
        {
            template = EmailText.ReviveDocumentLink(EmailText.WithoutSignature(template, signature));
            DocumentFlow.AdoptDealDocument(db, activity, template);
            emailContract = "\n\n" + EmailText.SubjectContract
                + (string.IsNullOrWhiteSpace(signature) ? "" : "\n\n" + EmailText.SignatureContract);
        }

        var protectedTemplate = WidgetGuard.Protect(template, out var widgets);
        if (!widgets.IsEmpty || widgets.Malformed > 0)
            App.Log.Info($"AiEnrichActivityDescription: '{activity.Name}' — protected {widgets.Count} interactive blocks"
                + (widgets.Malformed > 0 ? $", {widgets.Malformed} MALFORMED (the wrapper element does not close — unprotected, fix the template)" : "."));

        protectedTemplate = RenderScriptPlaceholders(activity, protectedTemplate, document, preserveUnresolved: true);

        var input = BuildScriptInput(db, activity, prev, prevReady, document, protectedTemplate, widgets, note, wholeDeal);
        App.Log.Info("AI Input", input);

        var purpose = (activity.Type == ActivityType.OutgoingEmail ? "the outgoing e-mail" : "the activity script")
            + $" of '{activity.DefaultActivity?.Name ?? activity.Name}' (the template's Input Prompt, or a default '{PromptLookup.RoleFor(activity)?.Name}' prompt)";

        bool fullMode = !(templateSource?.PersonalizeByEdits ?? false);

        try
        {
            ActivityAi.RunAiTracked(db, activity, () =>
            {
                string body;
                WidgetGuard.RestoreReport report;

                var subject = "";
                string Ask(string text, string contract)
                {
                    var answer = ActivityAi.RunPrompt(db, setting, text, contract + emailContract, purpose);
                    if (!isEmail)
                        return answer;
                    answer = EmailText.ReviveDocumentLink(EmailText.TakeSubject(answer, out var written));
                    if (written.Length > 0)
                        subject = written;
                    return answer;
                }

                if (fullMode)
                {

                    var raw = HtmlUtils.NormalizeAiHtml(Ask(input, PersonalizeOutputContract));
                    body = WidgetGuard.Restore(RenderScriptPlaceholders(activity, raw, document), widgets, out report);

                    if (!report.Ok)
                    {
                        App.Log.Warning($"AiEnrichActivityDescription: '{activity.Name}' — interactive blocks: {report}; retrying once.");
                        raw = HtmlUtils.NormalizeAiHtml(Ask(input + "\n\n" + WidgetGuard.RetryReminder(widgets), PersonalizeOutputContract));
                        body = WidgetGuard.Restore(RenderScriptPlaceholders(activity, raw, document), widgets, out report);
                    }
                }
                else
                {

                    var raw = Ask(input, AiService.EditProtocolInstructions);
                    var edited = AiService.ApplyEditBlocks(protectedTemplate, raw, out var unresolved);

                    if (unresolved > 0)
                    {
                        App.Log.Warning($"AiEnrichActivityDescription: '{activity.Name}' — {unresolved} edit block(s) could not be placed; falling back to a full rewrite.");
                        edited = HtmlUtils.NormalizeAiHtml(Ask(input, PersonalizeOutputContract));
                    }

                    body = WidgetGuard.Restore(RenderScriptPlaceholders(activity, edited, document), widgets, out report);
                }

                if (!report.Ok)
                    throw new InvalidOperationException($"Personalization damaged the interactive blocks ({report}).");

                if (!widgets.IsEmpty)
                    App.Log.Info($"AiEnrichActivityDescription: '{activity.Name}' — interactive blocks {report}.");

                if (isEmail)
                {
                    body = EmailText.WithSignature(body, signature);
                    ApplyEmailSubject(db, activity, subject);
                }

                activity.Description = body;

                if (!string.IsNullOrEmpty(activity.ErrorMessage) && activity.ErrorMessage.Contains("The text could not be generated"))
                    activity.ErrorMessage = "";

                ActivityEvidence.SetDescriptionBaseline(activity, body);

                activity.WaitingForPreviousActivity = false;
            });

            ConfigStampUtils.StampWritten(db, activity);
            AiOwnership.Release(db, activity, "text written");
            PrepareInvitationOfAgreedMeeting(db, activity);
            return EnrichOutcome.Written;
        }
        catch (Exception ex)
        {

            activity.ErrorMessage = ActivityRecovery.AiFailureMessage(ex,
                $"The text could not be generated, the unmodified template remains — DO NOT SEND. {ex.Message}");
            activity.WaitingForPreviousActivity = true;
            try { db.SaveChanges(); } catch {   }

            App.Log.Error("AiEnrichActivityDescription failed; leaving template description", ex);
            return EnrichOutcome.Failed;
        }
    }

    private static void ApplyEmailSubject(AppDatabase db, Activity activity, string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return;

        var templateSubject = activity.DefaultActivity?.EmailSubject;
        var rendered = EmailUtils.RenderSubjectForActivity(db, activity, templateSubject,
            activity.Contact ?? activity.Deal?.Contact);
        if (!EmailText.SubjectIsNobodys(activity.EmailSubject, templateSubject, rendered))
        {
            App.Log.Debug($"AiEnrichActivityDescription: '{activity.Name}' keeps its subject '{activity.EmailSubject}' - it is not the template's, somebody wrote it.");
            return;
        }

        activity.EmailSubject = subject;
        App.Log.Info($"AiEnrichActivityDescription: '{activity.Name}' - subject written by the model: '{subject}'.");
    }

    private static void PrepareInvitationOfAgreedMeeting(AppDatabase db, Activity activity)
    {
        if (activity?.Type != ActivityType.Meeting)
            return;
        try
        {
            ActivityIntake.PrepareInvitation(db, activity, ActivityUtils.SafeAssignedTo(activity));
        }
        catch (Exception ex)
        {
            App.Log.Warning($"AiEnrichActivityDescription: the invitation of '{activity.Name}' was not prepared ({ex.Message}); the Prepare invitation button does it.");
        }
    }

    internal static bool WaitsForRepOnSource(AppDatabase db, Activity source)
        => source != null
           && CallEvidenceRunner.IsCall(source)
           && !ActivityUtils.IsCancelled(source)
           && !ActivityEvidence.AwaitsNewRecording(db, source)
           && !ActivityStatus.IsEvaluationComplete(db, source);

    internal static Activity SourceOf(AppDatabase db, Activity activity)
        => activity == null ? null : ResolveScriptSource(db, activity, activity.PreviousActivity, log: false);

    private static Activity ResolveScriptSource(AppDatabase db, Activity activity, Activity prev, bool log = true)
    {

        if (ActivityUtils.IsCancelled(prev))
        {
            var recorded = ActivityEvidence.FindPreviousActivityWithTranscript(db, activity);
            if (log)
                App.Log.Info($"AiEnrichActivityDescription: previous activity '{prev.Name}' is cancelled, "
                    + $"using '{recorded?.Name ?? "(no recorded call on this deal)"}' as the source instead");
            return recorded;
        }

        if (activity.Type == ActivityType.OutgoingEmail && activity.GeneratedDocument != null
            && (prev == null || (!ActivityStatus.IsEvaluationComplete(db, prev) && !ActivityStatus.ExpectsEvaluation(db, prev))))
        {
            var recorded = ActivityEvidence.FindPreviousActivityWithTranscript(db, activity);
            return recorded != null && ActivityStatus.IsEvaluationComplete(db, recorded) ? recorded : null;
        }

        if (activity.Type == ActivityType.OutgoingEmail
            && prev != null
            && !ActivityStatus.ExpectsEvaluation(db, prev)
            && !ActivityStatus.IsEvaluationComplete(db, prev))
        {
            var recorded = ActivityEvidence.FindPreviousActivityWithTranscript(db, activity);
            if (recorded != null)
            {
                if (log)
                    App.Log.Info($"AiEnrichActivityDescription: e-mail '{activity.Name}' hangs off '{prev.Name}', "
                        + $"which is not a recorded activity — using '{recorded.Name}' as the transcript source.");
                return recorded;
            }
        }

        return prev;
    }

    internal static GeneratedDocument LatestDocument(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return null;

        return db.GeneratedDocumentSet
            .Where(o => o.Deal == deal && o.DocumentStatus != DocumentStatus.CANCELED)
            .OrderByDescending(o => o.DateCreated)
            .ThenByDescending(o => o.DocumentNumber)
            .FirstOrDefault();
    }

    internal static GeneratedDocument LatestUsableDocument(AppDatabase db, Deal deal, string caller)
    {
        var document = LatestDocument(db, deal);
        if (document != null && !DocumentFlow.IsUsableDocument(document, out _))
            document = db.GeneratedDocumentSet
                .Where(o => o.Deal == deal && o.DocumentStatus != DocumentStatus.CANCELED)
                .OrderByDescending(o => o.DateCreated).ThenByDescending(o => o.DocumentNumber).Take(10).ToList()
                .FirstOrDefault(o => DocumentFlow.IsUsableDocument(o, out _)) ?? document;

        if (document != null && !DocumentFlow.IsUsableDocument(document, out var reason))
        {
            App.Log.Warning($"{caller}: document '{document.DocumentNumber}' is not a usable document ({reason}) — not passing it to the prompt as context.");
            return null;
        }

        return document;
    }

    private static bool HasInquiryNote(Deal deal)
        => deal != null
            && (DealQualification.IsInquiry(deal) || deal.InquirySource != null)
            && !string.IsNullOrWhiteSpace(deal.Description);

    private static string BuildScriptInput(AppDatabase db, Activity activity, Activity prev, bool prevReady,
        GeneratedDocument document, string protectedTemplate, WidgetGuard.WidgetBag widgets, string note,
        bool wholeDeal = false)
    {
        bool hasNote = !string.IsNullOrWhiteSpace(note);

        var sb = new StringBuilder(CrmNames.ContextBlock(db, activity));
        if (activity.Deal != null)
        {
            sb.Append($"Deal {activity.Deal.Name} Description:\n{activity.Deal.Description}\n\n");
            sb.Append($"Deal stage:\n{activity.Deal.DealStage?.Code ?? "-"}\n\n");
        }

        if (prev?.ActivityState != null)
        {
            var outcome = prev.ActivityState.Code;

            var meaning = SystemTexts.LineFor(SystemTexts.Get(db, DefaultPromptFor.OUTCOME_MEANINGS), outcome);
            sb.Append($"Outcome the rep recorded on '{prev.Name}':\n{outcome}{(string.IsNullOrWhiteSpace(meaning) ? "" : " — " + meaning)}\n\n");
        }

        if (prevReady)
        {
            sb.Append($"Previous {prev.Name} Meeting Transcript:\n{ActivityEvidence.CallEvidence(db, prev)}\n\n");
            sb.Append($"Previous Activity Assessment:\n{ActivityEvidence.AssessmentOf(db, prev)}\n\n");
            sb.Append($"Previous Activity Summary:\n{ActivityEvidence.SummaryOf(db, prev)}\n\n");

            sb.Append($"Operator Notes:\n{WidgetGuard.Summarize(prev.Description)}\n\n");

            if (!string.IsNullOrWhiteSpace(prev.ApiPayload))
                sb.Append($"Numbers the rep captured on the call (JSON, authoritative):\n{prev.ApiPayload}\n\n");
        }

        if (wholeDeal && activity.Deal != null)
        {
            var history = DealUtils.ActivityHistoryBlocks(db, activity.Deal, includeTranscripts: false, exclude: activity);
            if (history.Count > 0)
                sb.Append("History of the deal (every activity, oldest first):\n" + string.Join("\n\n", history) + "\n\n");
        }

        if (document != null)
            sb.Append($"Offer / Proposal:\n{WidgetGuard.Summarize(document.Body)}\n\n");
        sb.Append($"Activity Description Template:\n{protectedTemplate}\n\n");
        if (!widgets.IsEmpty)
            sb.Append(WidgetGuard.DescribeBag(widgets) + "\n");
        if (hasNote)
            sb.Append($"Important user note: {note}\n");

        return sb.ToString();
    }

    internal static string RenderPlainDescription(Activity activity, string template, Contact contact)
    {
        var deal = activity?.Deal;
        var document = activity?.GeneratedDocument;
        var rendered = DocumentFlow.FillDocumentPlaceholders(template, deal, contact ?? deal?.Contact,
            document?.DocumentNumber, document);
        return TemplateService.Render(rendered, activity, contact, deal);
    }

    private static string RenderScriptPlaceholders(Activity activity, string body, GeneratedDocument document,
        bool preserveUnresolved = false)
    {
        if (string.IsNullOrWhiteSpace(body))
            return body;

        var deal = activity.Deal;
        var contact = activity.Contact ?? deal?.Contact;

        if (preserveUnresolved)
            return TemplateService.Render(body, activity, contact, deal, preserveUnresolved: true);

        var isEmail = activity.Type == ActivityType.OutgoingEmail;
        var linked = isEmail ? activity.GeneratedDocument ?? document : document;
        var rendered = DocumentFlow.FillDocumentPlaceholders(body, deal, contact, linked?.DocumentNumber, linked);
        return isEmail
            ? EmailText.KeepDocumentLink(rendered, t => TemplateService.Render(t, activity, contact, deal))
            : TemplateService.Render(rendered, activity, contact, deal);
    }
}
