namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityChain
{

    internal static Activity AddFollowUpActivity(AppDatabase db, Activity source, DefaultActivity next,
        Deal deal, string composedName)
    {
        var assignee = FollowUpAssignee(source, next, deal);
        var born = new Activity
        {
            Name = composedName,
            Description = next.Description ?? "",
            Type = next.Type,
            AssignedTo = assignee,
            Deal = deal,

            Contact = source.Contact ?? deal?.Contact,
            PreviousActivity = source,
            GeneratedDocument = InheritsSourceDocument(next) ? source.GeneratedDocument : null,
            DefaultActivity = next,

            Product = source.Product,
            PriceTier = source.PriceTier,

            ItemProductStep = source.ItemProductStep,

            PlannedTo = CallPlanner.PlanFor(assignee, DateTime.Now.AddDays(next.DaysOffset)),

            Duration = CallPlanner.TemplateDuration(next),

            StepVisibility = next.StepVisibility,
        };

        AiOwnership.ApplyBirthState(db, born, next);
        var a = db.ActivitySet.Add(born);

        ProductFamilyUtils.SeedFromDeal(db, a);

        ForgetStepChildren(db, source);
        return a;
    }

    internal static Activity AddDocumentFollowUp(AppDatabase db, GeneratedDocument document, DefaultActivity next)
    {
        var deal = document.Deal;
        var contact = DocumentFlow.ContactOf(document);

        var assignee = next.DefaultAssignmentTo ?? deal?.Owner ?? document.SourceActivity?.AssignedTo ?? document.Owner;

        var itemStep = DealSteps.IsStepOfAnotherProduct(document.SourceActivity, deal) ? document.SourceActivity : null;
        var born = new Activity
        {
            Name = ActivityUtils.ComposeActivityName(next.Name, deal, contact),
            Description = next.Description ?? "",
            Type = next.Type,
            AssignedTo = assignee,
            Deal = deal,
            DealStage = deal?.DealStage ?? DealStage._0NONE,
            Contact = contact,
            PreviousActivity = document.SourceActivity,
            GeneratedDocument = document,
            DefaultActivity = next,
            Tenant = document.Tenant ?? deal?.Tenant,
            Product = itemStep?.Product ?? document.Product ?? deal?.Product,
            PriceTier = itemStep != null ? itemStep.PriceTier : deal?.PriceTier,
            ItemProductStep = itemStep != null,
            PlannedTo = CallPlanner.PlanFor(assignee, DateTime.Now.AddDays(next.DaysOffset)),
            Duration = CallPlanner.TemplateDuration(next),
            StepVisibility = next.StepVisibility,
        };
        AiOwnership.ApplyBirthState(db, born, next);
        var a = db.ActivitySet.Add(born);
        ProductFamilyUtils.SeedFromDeal(db, a);
        return a;
    }

    internal static AppUser FollowUpAssignee(Activity source, DefaultActivity next, Deal deal)
    {
        if (next?.DefaultAssignmentTo != null)
            return next.DefaultAssignmentTo;
        if (source?.DefaultActivity?.DefaultAssignmentTo != null && deal?.Owner != null)
            return deal.Owner;
        return source?.AssignedTo;
    }

    internal static bool InheritsSourceDocument(DefaultActivity next)
    {
        if (next == null || next.StepOperation != StepOperation.DOCUMENT_FILL)
            return true;

        return next?.DocumentTemplate == null;
    }

    internal static void ForgetStepChildren(AppDatabase db, Activity call)
    {
        if (call == null)
            return;

        ActivityEvidence.AssessmentChildMemo.GetOrCreateValue(db).TryRemove(call.Id, out _);
    }

    internal static List<Activity> ChildStepsOf(AppDatabase db, Activity parent) =>
        db.ActivitySet
            .Where(a => a.PreviousActivity == parent && a.ActivityState != ActivityState.CANCEL)
            .ToList()
            .Where(a => !StepRunner.IsPlainActivity(a?.DefaultActivity))
            .ToList();

    internal static void RefreshEvidenceReaders(AppDatabase db, Activity call)
    {
        var evidence = ActivityEvidence.CallEvidence(db, call);
        if (evidence == null)
            return;

        var fingerprint = StepRunner.Fingerprint("evidence", evidence);
        if (EngineQueue.EvidenceAlreadyRead(db, call, fingerprint))
        {
            App.Log.Info($"RefreshEvidenceReaders: '{call.Name}' — the readers already ran for this evidence ({fingerprint}), skipping.");
            return;
        }

        EngineQueue.TrackEvidenceReaders(db, call, fingerprint, () => ReadEvidence(db, call, evidence));
    }

    private static void ReadEvidence(AppDatabase db, Activity root, string evidence)
    {

        var evidenceReadersSkipped = evidence.Length < ThinEvidenceChars
            && !ActivityEvidence.IsSalesNotes(evidence);
        if (evidenceReadersSkipped)
        {
            App.Log.Info($"RefreshEvidenceReaders: '{root.Name}' — the transcript is {evidence.Length} chars "
                + $"(under {ThinEvidenceChars}), too little to carry a fact; the widget backfill and the identity are skipped.");
        }
        else
        {
            try { WidgetValues.BackfillWidgetValuesFromEvidence(db, root); }
            catch (Exception ex) { App.Log.Error($"RefreshEvidenceReaders: widget backfill of '{root.Name}' failed", ex); }
        }

        try { NextMeetingDate.RefreshFollowUpDatesFromEvidence(db, root); }
        catch (Exception ex) { App.Log.Error($"RefreshEvidenceReaders: follow-up dates of '{root.Name}' failed", ex); }

        if (!evidenceReadersSkipped)
        {
            try { InquiryIdentityUtils.ExtractFromEvidence(db, root); }
            catch (Exception ex) { App.Log.Error($"RefreshEvidenceReaders: identity of '{root.Name}' failed", ex); }
        }
    }

    internal const int ThinEvidenceChars = 400;

    internal static void EnsureEvidenceFollowers(AppDatabase db, Activity root)
    {
        if (root == null)
            return;

        var rerun = new List<Activity>();

        lock (StepRunner.GateOf(root))
        {
            var selected = ProductFamilyUtils.SelectedProduct(root);

            var rootEvidence = StepRunner.ReadPreviousOutput(db, root);

            foreach (var template in StepRunner.ImplicitSteps(db, root, selected))
            {

                if (StepRunner.RequiresDeal(template) && root?.Deal == null)
                {
                    App.Log.Debug($"EnsureEvidenceFollowers: step '{template.Name}' after '{root.Name}' skipped — "
                        + "it applies to a deal and the activity has none.");
                    continue;
                }

                if (StepRunner.IsAssessmentStep(template))
                {
                    var thinTranscript = (rootEvidence ?? "").Length < ThinEvidenceChars && !ActivityEvidence.IsSalesNotes(rootEvidence);
                    if (CallEvidenceRunner.IsShortOrUnheldCall(root) || thinTranscript)
                    {
                        App.Log.Info($"EnsureEvidenceFollowers: assessment '{template.Name}' after '{root.Name}' skipped - "
                            + "call is cancelled/no-response, under 3 minutes, or transcript is under 400 chars.");
                        continue;
                    }
                }

                var freshFingerprint = StepRunner.Fingerprint(
                    template.StepOperation?.Code, rootEvidence);

                var existing = db.ActivitySet
                    .Where(a => a.PreviousActivity == root && a.DefaultActivity == template
                        && a.ActivityState != ActivityState.CANCEL)
                    .ToList();

                var cancelledForThisEvidence = db.ActivitySet
                    .Where(a => a.PreviousActivity == root && a.DefaultActivity == template
                        && a.ActivityState == ActivityState.CANCEL)
                    .ToList()
                    .Any(a =>
                    {
                        var stamp = StepRunner.StepFingerprintOf(a);
                        return stamp == null
                            ? string.IsNullOrWhiteSpace(a.ActivitySummary)
                            : stamp == freshFingerprint;
                    });

                if (cancelledForThisEvidence && !existing.Any())
                {
                    App.Log.Info($"EnsureEvidenceFollowers: implicit step '{template.Name}' after '{root.Name}' — "
                        + "a step for this very evidence was cancelled by hand, not creating it again.");
                    continue;
                }

                if (existing.Count == 0)
                {
                    var deal = root?.Deal;
                    var stepName = $"{root.Name} - {template.Name}";
                    var name = ActivityUtils.ComposeActivityName(stepName, deal, root?.Contact);
                    AddFollowUpActivity(db, root, template, deal, name);
                    db.SaveChanges();
                    App.Log.Info($"EnsureEvidenceFollowers: implicit step '{template.Name}' after '{root.Name}' — "
                        + "evidence ready; created, execution left to OnNewActivity.");
                    continue;
                }

                var hasOpenSibling = existing.Any(c => c.ActivityState != ActivityState.CLOSE);
                var hasFreshSibling = existing.Any(c => StepRunner.StepFingerprintOf(c) == freshFingerprint);

                foreach (var child in existing)
                {
                    var closed = child.ActivityState == ActivityState.CLOSE;

                    var humanAck = !template.AutoComplete && !StepRunner.IsPlainActivity(template);

                    if (closed && humanAck)
                    {

                        if (hasOpenSibling || hasFreshSibling
                            || StepRunner.StepFingerprintOf(child) == freshFingerprint)
                            continue;

                        var deal = root?.Deal;
                        var stepName = $"{root.Name} - {template.Name}";
                        var name = ActivityUtils.ComposeActivityName(stepName, deal, root?.Contact);
                        AddFollowUpActivity(db, root, template, deal, name);
                        db.SaveChanges();
                        App.Log.Info($"EnsureEvidenceFollowers: '{child.Name}' is closed (read-acknowledgement, §11) "
                            + "and the evidence changed — creating a new step instead of overwriting; execution left to OnNewActivity.");
                        hasOpenSibling = true;
                    }
                    else
                    {
                        rerun.Add(child);
                    }
                }
            }
        }

        foreach (var child in rerun)
            EngineQueue.EnqueueStep(db, child);
    }

    public static void ProcessAudioRecording(AppDatabase db, Activity activity)
    {

        if (ActivityUtils.SkipBecauseCancelled(activity, "ProcessAudioRecording"))
            return;

        if (!CallEvidenceRunner.IsCall(activity))
        {
            App.Log.Warning($"ProcessAudioRecording: '{activity.Name}' is a {activity.Type?.Code} - only calls and "
                + "meetings are transcribed; the recording stays as an attachment.");
            return;
        }

        EngineQueue.EnqueueAudio(db, activity, EngineQueue.OpTranscribe);
        App.Log.Info($"ProcessAudioRecording: '{activity.Name}' queued for transcription.");
    }

    public static void RegenerateTranscript(AppDatabase db, Activity activity, bool useBackup = false)
    {
        if (activity == null)
            throw new BusinessException(App.Translations.Activities.NoLongerExists);
        if (ActivityUtils.IsCancelled(activity))
            throw new BusinessException(App.Translations.Activities.CancelledNotTranscribed);
        if (!CallEvidenceRunner.IsCall(activity))
            throw new BusinessException(App.Translations.Activities.OnlyCallsTranscribed);
        if (!ActivityEvidence.HasAnyRecording(db, activity))
            throw new BusinessException(App.Translations.Activities.NoRecording);
        if (useBackup && !CallEvidenceRunner.HasTranscriptBackup(db, activity))
            throw new BusinessException(App.Translations.Calls.NoTranscriptBackup);

        var row = EngineQueue.EnqueueAudio(db, activity, EngineQueue.OpTranscribe, force: true, useBackup: useBackup);
        if (row == null)
            throw new BusinessException(App.Translations.Activities.TranscriptNotQueued);

        App.Log.Info($"RegenerateTranscript: '{activity.Name}' queued for a forced transcription of the latest recording{(useBackup ? " with the backup model" : "")}.");
    }

    public static void HandleStateChange(AppDatabase db, Activity activity)
    {

        var state = activity.ActivityState;
        bool completed = ActivityStatus.IsCompletedState(state);

        App.Log.Info($"HandleStateChange: activity '{activity.Name}' (id={activity.Id}) state={state.Code}; deal={(activity.Deal?.Name ?? "-")}");

        if (completed)
            WidgetValues.CaptureWidgetValues(db, activity);

        if (completed)
        {
            PullTwilioRecording(db, activity);
            PullFirefliesAudioIfMissing(db, activity);

            if (CallEvidenceRunner.IsCall(activity) && !ActivityStatus.RecordingStillOnTheWay(db, activity))
            {
                try { CallEvidenceRunner.EnsureMissingRecordingTask(db, activity, () => App.Translations.Calls.WhyNobodyFetches); }
                catch (Exception ex) { App.Log.Error($"HandleStateChange: the missing-recording task of '{activity.Name}' failed", ex); }
            }

            if (StepRunner.IsPlainActivity(activity.DefaultActivity))
            {
                if (activity.WaitingForPreviousActivity)
                    activity.WaitingForPreviousActivity = false;
                EngineQueue.CancelOpenDescribes(db, activity, "the activity was finished");
            }
        }

        if (state == ActivityState.CANCEL
            && TenantConfig.MicrosoftOf(TenantConfig.TenantIdOf(activity)).CalendarAutoPush
            && !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
        {
            try
            {
                var unpush = CalendarSync.Unpush(db, activity);
                App.Log.Info($"HandleStateChange: calendar cancel for '{activity.Name}': {unpush.Message}");
            }
            catch (Exception ex)
            {
                App.Log.Error($"HandleStateChange: calendar cancel failed for '{activity.Name}'", ex);
            }
        }

        if (state == ActivityState.NORESPONSE)
        {
            try { ActivityEvidence.VoidEvidenceOnNoResponse(db, activity); }
            catch (Exception ex) { App.Log.Error($"HandleStateChange: VoidEvidenceOnNoResponse failed for '{activity.Name}'", ex); }
        }

        if (state == ActivityState.CANCEL)
            DocumentFlow.CancelWithDocumentStep(db, activity);

        if ((state == ActivityState.CANCEL || state == ActivityState.NORESPONSE) && CallEvidenceRunner.IsCall(activity))
            EngineQueue.RequeueParkedDependents(db, activity, $"'{activity.Name}' was set to {state.Code}");

        if ((state == ActivityState.CLOSE || state == ActivityState.CANCEL) && StepRunner.IsCommitmentsStep(activity.DefaultActivity))
        {
            try
            {
                var dismissed = ActivityProposals.DismissPending(db, activity);
                if (dismissed > 0)
                    App.Log.Info($"HandleStateChange: '{activity.Name}' set to {state.Code} - {dismissed} undecided proposal(s) dismissed.");
            }
            catch (Exception ex)
            {
                App.Log.Error($"HandleStateChange: dismissing the proposals of '{activity.Name}' failed", ex);
            }
        }

        ActivityOutcomes.CreateResultActivities(db, activity);

        if (state == ActivityState.SEND)
            SendEmailOnManualSend(db, activity);

    }

    private static void PullTwilioRecording(AppDatabase db, Activity activity)
    {
        if (string.IsNullOrWhiteSpace(activity.VoipCallId) || ActivityEvidence.HasAnyRecording(db, activity))
            return;

        var caller = db.AppUserSet.FirstOrDefault(u => u.Account == activity.UserCreated) ?? activity.AssignedTo;
        if (caller?.VoipProvider != null && caller.VoipProvider != VoipProvider.Twilio)
            return;

        try
        {
            var api = new TwilioApi();
            var recording = api.GetRecording(activity.VoipCallId);
            activity.AudioRecording.AddRevision($"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp3", recording.Data);
        }
        catch (TwilioApi.RecordingNotReadyException)
        {

            App.Log.Info($"HandleStateChange: recording for '{activity.Name}' is not ready yet, leaving it to the Twilio webhook");
        }
        catch (Exception ex)
        {

            App.Log.Error($"HandleStateChange: could not download the Twilio recording for '{activity.Name}'", ex);
            activity.ErrorMessage = Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Activities.CallRecordNotFound);
        }
    }

    private static void PullFirefliesAudioIfMissing(AppDatabase db, Activity activity)
    {
        bool isCallOrMeeting = activity.Type == ActivityType.PhoneCall || activity.Type == ActivityType.Meeting;
        bool aiRunning = activity.AiStart.HasValue && !activity.AiStop.HasValue;

        if (!isCallOrMeeting
            || aiRunning
            || !string.IsNullOrWhiteSpace(activity.MeetingId)
            || ActivityEvidence.HasCallEvidence(db, activity)
            || ActivityEvidence.HasAnyRecording(db, activity)
            || !string.IsNullOrWhiteSpace(activity.VoipCallId))
            return;

        var meetingId = FirefliesUtils.FindMeetingIdForActivity(db, activity);
        if (string.IsNullOrWhiteSpace(meetingId))
            return;

        activity.MeetingId = meetingId;
        db.SaveChanges();

        App.Log.Info($"HandleStateChange: pulling Fireflies audio {meetingId} for '{activity.Name}'.");
        EngineQueue.ScheduleCommand(db, EngineQueue.CmdGetAudioFromFireflies,
            EngineQueue.FirefliesPayload(meetingId, activity, ActivityUtils.SafeAssignedTo(activity)),
            DateTime.Now, activity);
    }

    private static void SendEmailOnManualSend(AppDatabase db, Activity activity)
    {
        if (activity?.EmailSentAt != null)
            return;

        EmailUtils.SendActivityEmail(db, activity);
    }
}
