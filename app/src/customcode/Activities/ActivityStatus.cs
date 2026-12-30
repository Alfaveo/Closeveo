namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityStatus
{

    private const int RecordingGraceHours = 12;

    internal static bool ExpectsEvaluation(AppDatabase db, Activity a) =>
        a != null

        && !ActivityEvidence.AwaitsNewRecording(db, a)
        && (

            !string.IsNullOrWhiteSpace(a.VoipCallId)
            || !string.IsNullOrWhiteSpace(a.MeetingId)
            || ActivityEvidence.HasAnyRecording(db, a)
            || ExpectsRecordingSoon(db, a));

    internal static bool ExpectsRecordingSoon(AppDatabase db, Activity a)
    {
        if (a.Type != ActivityType.PhoneCall && a.Type != ActivityType.Meeting)
            return false;

        if (OdorikCalls.IsMissedCall(a))
            return false;

        var state = a.ActivityState;
        bool wrappedUp = state == ActivityState.NEXT || state == ActivityState.STAY
            || state == ActivityState.CLOSE || state == ActivityState.WON || state == ActivityState.LOST;
        if (!wrappedUp)
            return false;

        if (!(a.PlannedTo.HasValue && a.PlannedTo.Value > DateTime.Now.AddHours(-RecordingGraceHours)))
            return false;

        return !ActivityEvidence.HasCallEvidence(db, a);
    }

    internal static string DescribeMissingEvidence(AppDatabase db, Activity call) =>
        RecordingStillOnTheWay(db, call)
            ? App.Translations.Status.RecordingOnTheWay
            : App.Translations.Status.NoRecordingComing;

    internal static bool RecordingStillOnTheWay(AppDatabase db, Activity call)
    {
        if (call == null)
            return false;

        if (!string.IsNullOrWhiteSpace(call.MeetingId) || !string.IsNullOrWhiteSpace(call.VoipCallId))
            return true;

        return call.PlannedTo.HasValue
            && call.PlannedTo.Value > DateTime.Now.AddHours(-ActivityRecovery.RecordingRecoveryToHours)
            && ExpectsRecordingSoon(db, call);
    }

    internal static bool IsEvaluationComplete(AppDatabase db, Activity a) =>
        CallEvidenceRunner.IsCall(a)
        && !string.IsNullOrWhiteSpace(ActivityEvidence.SummaryOf(db, a));

    internal static bool IsAwaitingEvaluation(AppDatabase db, Activity a) =>
        ExpectsEvaluation(db, a) && !IsEvaluationComplete(db, a);

    public const int AssessmentWaitMinutes = 30;

    internal static bool IsAwaitingAssessment(AppDatabase db, Activity call)
    {
        if (!CallEvidenceRunner.IsCall(call))
            return false;

        var step = ActivityEvidence.FindAssessmentChild(db, call);
        if (step == null || !string.IsNullOrWhiteSpace(step.ActivitySummary))
            return false;

        var failedOrSkipped = !string.IsNullOrWhiteSpace(step.ErrorMessage) && !step.WaitingForPreviousActivity;
        return !failedOrSkipped
            && step.DateCreated > DateTime.Now.AddMinutes(-AssessmentWaitMinutes);
    }

    public static string DescribeWaitingFor(AppDatabase db, Activity activity)
    {
        if (activity == null || !activity.WaitingForPreviousActivity)
            return "";

        var plain = StepRunner.IsPlainActivity(activity.DefaultActivity);
        var source = plain ? ScriptPersonalization.SourceOf(db, activity) : activity.PreviousActivity;

        var liveWait = StepRunner.LiveWaitReason(db, activity);

        if (IsAwaitingEvaluation(db, source))
        {
            var failed = DescribeFailedEvidence(db, source);
            if (failed != null)
                return failed;
            return RecordingStillOnTheWay(db, source) && !ActivityEvidence.HasAnyRecording(db, source)
                ? Texts.Format(App.Translations.Status.WaitingForEvaluationRecording, source.Name)
                : Texts.Format(App.Translations.Status.WaitingForEvaluation, source.Name);
        }

        if (plain && ScriptPersonalization.WaitsForRepOnSource(db, source))
            return ActivityEvidence.HasCallEvidence(db, source)
                ? Texts.Format(App.Translations.Status.SourceTranscriptNoSummary, source.Name)
                : Texts.Format(App.Translations.Status.SourceNoEvidence, source.Name);

        if (plain && IsAwaitingAssessment(db, source))
            return Texts.Format(App.Translations.Status.WaitingForAssessment, source.Name, AssessmentWaitMinutes);

        var pendingOffer = DocumentFlow.FindBlockingDocument(db, activity);
        if (pendingOffer != null)
            return Texts.Format(App.Translations.Status.WaitingForOffer, pendingOffer);

        if (DocumentFlow.WaitsForDocument(db, activity))
            return App.Translations.Documents.EmailWaitsForConfirmation;

        if (liveWait != null)
            return liveWait;

        return DescribeUnfinishedRun(db, activity);
    }

    private static string DescribeFailedEvidence(AppDatabase db, Activity source)
    {
        var newest = EngineQueue.NewestRunOf(db, source);
        if (newest == null || newest.State != EngineQueue.Failed || newest.Kind != EngineQueue.KindAudio
            || EngineQueue.RetryPending(newest, source, DateTime.Now))
            return null;
        return Texts.Format(App.Translations.Status.EvaluationFailed, source.Name, EngineQueue.WorkLabel(newest));
    }

    private static string DescribeUnfinishedRun(AppDatabase db, Activity activity)
    {
        var retry = EngineQueue.DescribePendingRetry(db, activity);
        if (retry != null)
            return retry;

        var work = EngineQueue.Capitalize(EngineQueue.WorkLabel(EngineQueue.NewestRunOf(db, activity)));

        var cap = ActivityRecovery.MaxRecoveryAttemptsFor(activity);
        return EngineQueue.AttemptsOf(db, activity).Attempts >= cap
            ? Texts.Format(App.Translations.Status.UnfinishedNoRetry, work, cap)
            : Texts.Format(App.Translations.Status.UnfinishedRetry, work);
    }

    public static string DescribeActivityStatus(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return "";

        var notice = NoticeText(activity);
        if (!string.IsNullOrEmpty(notice))
            return notice;

        var queued = EngineQueue.DescribeOpenRun(db, activity);
        if (queued != null)
            return queued;

        if (IsAiRunning(activity))
            return Texts.Format(App.Translations.Status.AiWorking, activity.AiStart.Value.ToShortTimeString());

        var waiting = DescribeWaitingFor(db, activity);
        if (!string.IsNullOrEmpty(waiting))
            return waiting;

        var retry = EngineQueue.DescribePendingRetry(db, activity);
        if (retry != null)
            return retry;

        if (IsAiStale(activity) && !EngineQueue.HasLiveRun(db, activity))
            return DescribeUnfinishedRun(db, activity);

        if (activity.ActivityState == ActivityState.AI)
            return AiPreparingSentence;

        return "";
    }

    internal static string AiPreparingSentence => App.Translations.Status.AiPreparing;

    internal const string NoticeMarker = "NOTICE:";

    public static bool HasNotice(Activity activity)
        => (activity?.ErrorMessage ?? "").StartsWith(NoticeMarker, StringComparison.Ordinal);

    internal static string NoticeText(Activity activity)
        => HasNotice(activity) ? activity.ErrorMessage.Substring(NoticeMarker.Length).Trim() : "";

    public static bool HasRealError(AppDatabase db, Activity activity)
        => activity != null
           && !string.IsNullOrWhiteSpace(activity.ErrorMessage)
           && !HasNotice(activity)
           && StepRunner.LiveWaitReason(db, activity) == null;

    public const int AiStaleAfterMinutes = 15;

    public static bool IsAiRunning(Activity activity)
        => activity?.AiStart != null && activity.AiStop == null
           && (DateTime.Now - activity.AiStart.Value).TotalMinutes < AiStaleAfterMinutes;

    public static bool IsAiStale(Activity activity)
        => activity?.AiStart != null && activity.AiStop == null
           && (DateTime.Now - activity.AiStart.Value).TotalMinutes >= AiStaleAfterMinutes;

    internal static bool IsCompletedState(ActivityState state) =>
        state == ActivityState.NEXT || state == ActivityState.STAY || state == ActivityState.CLOSE
        || state == ActivityState.WON || state == ActivityState.LOST;

    internal static bool IsFinished(ActivityState state) =>
        IsCompletedState(state) || state == ActivityState.SEND;
}
