namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityRecovery
{

    public const int RecoveryMaxAttempts = 3;

    public const int RecoveryMaxAttemptsTransient = 12;

    public const string TransientAiFailurePrefix = "Temporary AI service failure, the step is retried automatically. ";

    public const string PermanentFailureMarker = "Retrying will not help";

    internal static bool IsPermanentFailure(string text)
        => !string.IsNullOrEmpty(text) && text.Contains(PermanentFailureMarker, StringComparison.Ordinal);

    internal static bool FailedOnTransientAiFault(Activity a)
        => a?.ErrorMessage != null
           && (a.ErrorMessage.StartsWith(TransientAiFailurePrefix, StringComparison.Ordinal)
               || Texts.StartsWithAny(a.ErrorMessage, () => App.Translations.Engine.TransientAiFailure));

    internal static int MaxRecoveryAttemptsFor(Activity a)
        => FailedOnTransientAiFault(a) ? RecoveryMaxAttemptsTransient : RecoveryMaxAttempts;

    internal static int MaxRecoveryAttemptsFor(string error)
        => !string.IsNullOrWhiteSpace(error)
           && (error.StartsWith(TransientAiFailurePrefix, StringComparison.Ordinal)
               || Texts.StartsWithAny(error, () => App.Translations.Engine.TransientAiFailure))
            ? RecoveryMaxAttemptsTransient : RecoveryMaxAttempts;

    internal static string AiFailureMessage(Exception ex, string text)
        => (AiService.IsTransientFailure(ex) ? App.Translations.Engine.TransientAiFailure + " " : "") + text;

    public const int RecoveryRetryAfterMinutes = 15;

    public const int RecoveryBatchSize = 5;

    internal static bool IsStuck(AppDatabase db, Activity a, DateTime staleBefore)
    {
        if (a == null || a.ActivityState == ActivityState.CANCEL)
            return false;

        if (a.AiStart != null && a.AiStop == null && a.AiStart > staleBefore)
            return false;

        if (EngineQueue.HasLiveRun(db, a))
            return false;

        if (a.AiStart != null && a.AiStop == null && a.AiStart <= staleBefore)
            return !EngineQueue.FinishedRunSince(db, a, a.AiStart.Value);

        if (IsOrphanStep(db, a, staleBefore))
            return true;

        if (a.WaitingForPreviousActivity)
        {

            if (!StepRunner.IsPlainActivity(a?.DefaultActivity))
                return StepRunner.LiveWaitReason(db, a) == null;

            var source = ScriptPersonalization.SourceOf(db, a);

            if (ActivityStatus.IsAwaitingEvaluation(db, source))
                return false;

            if (ActivityStatus.IsAwaitingAssessment(db, source))
                return false;

            if (ScriptPersonalization.WaitsForRepOnSource(db, source))
                return false;

            if (DocumentFlow.FindBlockingDocument(db, a) != null)
                return false;

            if (DocumentFlow.WaitsForDocument(db, a))
                return false;

            return true;
        }

        return false;
    }

    private static bool IsOrphanStep(AppDatabase db, Activity a, DateTime staleBefore)
    {

        if (!AiOwnership.IsOpen(a.ActivityState) || a.WaitingForPreviousActivity || a.AiStart != null)
            return false;
        if (!string.IsNullOrWhiteSpace(a.ActivitySummary) || !string.IsNullOrWhiteSpace(a.ErrorMessage))
            return false;
        if (a.DateCreated > staleBefore)
            return false;

        var da = a?.DefaultActivity;
        if (StepRunner.IsPlainActivity(da))
            return false;
        if (StepRunner.StepFingerprintOf(a) != null)
            return false;

        return StepRunner.LiveWaitReason(db, a) == null;
    }

    public const int RecordingRecoveryFromMinutes = 20;

    public const int RecordingRecoveryToHours = 3;

    public static void RecoverMissingRecordings(AppDatabase db)
    {
        try
        {
            var now = DateTime.Now;
            var from = now.AddHours(-RecordingRecoveryToHours);
            var to = now.AddMinutes(-RecordingRecoveryFromMinutes);

            var waiting = db.ActivitySet
                .Where(a => a.ActivityState != ActivityState.CANCEL
                            && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
                            && (a.MeetingId == null || a.MeetingId == "")
                            && (a.VoipCallId == null || a.VoipCallId == "")
                            && a.PlannedTo.HasValue
                            && a.PlannedTo.Value >= from
                            && a.PlannedTo.Value <= to)
                .AsEnumerable()

                .Where(a => !a.AudioRecording.HasAnyRevision())

                .Where(a => !(a.AiStart.HasValue && !a.AiStop.HasValue))
                .Where(a => !ActivityEvidence.HasCallEvidence(db, a))

                .Where(a => ActivityStatus.ExpectsRecordingSoon(db, a))
                .OrderBy(a => a.PlannedTo)
                .Take(RecoveryBatchSize)
                .ToList();

            if (waiting.Count == 0)
                return;

            App.Log.Info($"RecoverMissingRecordings: {waiting.Count} wrapped-up calls without a recording "
                + $"({RecordingRecoveryFromMinutes} min – {RecordingRecoveryToHours} h past their planned end), asking Fireflies.");

            foreach (var activity in waiting)
            {
                try
                {
                    var meetingId = FirefliesUtils.FindMeetingIdForActivity(db, activity);
                    if (string.IsNullOrWhiteSpace(meetingId))
                        continue;

                    activity.MeetingId = meetingId;
                    db.SaveChanges();

                    App.Log.Info($"RecoverMissingRecordings: '{activity.Name}' → Fireflies meeting {meetingId}, downloading audio. "
                        + "The webhook never delivered this recording.");

                    EngineQueue.ScheduleCommand(db, EngineQueue.CmdGetAudioFromFireflies,
                        EngineQueue.FirefliesPayload(meetingId, activity, ActivityUtils.SafeAssignedTo(activity)),
                        DateTime.Now, activity);
                }
                catch (Exception ex)
                {

                    App.Log.Error($"RecoverMissingRecordings: '{activity.Name}' failed", ex);
                }
            }
        }
        catch (Exception ex)
        {

            App.Log.Error("RecoverMissingRecordings failed", ex);
        }
    }

    internal const string RecordingLostMarker = "RECORDING-MISSING:";

    internal static string CustomerNumberOf(Activity a)
    {
        var number = a?.Contact?.Phone;
        if (string.IsNullOrWhiteSpace(number))
            number = a?.Deal?.Contact?.Phone;
        return (number ?? "").Trim();
    }

    public static void ReconcileMissingRecordingsWithOdorik(AppDatabase db)
    {
        try
        {
            var now = DateTime.Now;
            var from = now.AddHours(-RecordingRecoveryToHours);
            var to = now.AddMinutes(-RecordingRecoveryFromMinutes);

            var waiting = db.ActivitySet
                .Where(a => a.ActivityState != ActivityState.CANCEL
                            && a.Type == ActivityType.PhoneCall
                            && a.PlannedTo.HasValue
                            && a.PlannedTo.Value >= from
                            && a.PlannedTo.Value <= to)
                .AsEnumerable()
                .Where(a => !a.AudioRecording.HasAnyRevision())
                .Where(a => !(a.AiStart.HasValue && !a.AiStop.HasValue))
                .Where(a => !ActivityEvidence.HasCallEvidence(db, a))
                .Where(a => ActivityStatus.ExpectsRecordingSoon(db, a))
                .Where(a => CustomerNumberOf(a).Length > 0)
                .OrderBy(a => a.PlannedTo)
                .Take(RecoveryBatchSize)
                .ToList();

            if (waiting.Count == 0)
                return;

            var api = new OdorikApi();
            var calls = api.RecentCalls()
                .Where(c => c.Date != default)
                .ToList();

            foreach (var activity in waiting)
            {
                try
                {
                    var number = CustomerNumberOf(activity);

                    var planned = activity.PlannedTo.Value;
                    var match = calls
                        .Where(c => PhoneUtils.Same(c.SourceNumber, number) || PhoneUtils.Same(c.DestinationNumber, number))
                        .Select(c => new
                        {
                            Call = c,
                            Local = c.Date.Kind == DateTimeKind.Utc ? c.Date.ToLocalTime() : c.Date,
                        })
                        .Where(x => Math.Abs((x.Local - planned).TotalHours) <= RecordingRecoveryToHours)
                        .OrderBy(x => Math.Abs((x.Local - planned).TotalMinutes))
                        .FirstOrDefault();

                    if (match == null)
                        continue;

                    var acid = match.Call.ActiveCallId?.ToString() ?? "";
                    if (acid.Length > 0 && string.IsNullOrWhiteSpace(activity.VoipCallId))
                    {
                        activity.VoipCallId = acid;
                        db.SaveChanges();
                        App.Log.Info($"ReconcileMissingRecordingsWithOdorik: '{activity.Name}' matched Odorik call {acid} "
                            + $"({match.Local:dd.MM. HH:mm}, {match.Call.Status}, {match.Call.Length}s) by number {number} — "
                            + "id stamped so a late recording finds its way.");
                    }

                }
                catch (Exception ex)
                {
                    App.Log.Error($"ReconcileMissingRecordingsWithOdorik: '{activity.Name}' failed", ex);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log.Error("ReconcileMissingRecordingsWithOdorik failed", ex);
        }
    }

    public static void FlagRecordingsThatWillNotArrive(AppDatabase db)
    {
        try
        {
            var now = DateTime.Now;
            var expiredBefore = now.AddHours(-RecordingRecoveryToHours);

            var notOlderThan = now.AddHours(-RecordingRecoveryToHours * 2);

            var lost = db.ActivitySet
                .Where(a => a.ActivityState != ActivityState.CANCEL
                            && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
                            && a.PlannedTo.HasValue
                            && a.PlannedTo.Value < expiredBefore
                            && a.PlannedTo.Value >= notOlderThan
                            && (a.ActivitySummary == null || a.ActivitySummary == ""))
                .AsEnumerable()
                .Where(a => !a.AudioRecording.HasAnyRevision())
                .Where(a => !ActivityEvidence.HasCallEvidence(db, a))
                .Where(a => ActivityStatus.ExpectsRecordingSoon(db, a))
                .Take(RecoveryBatchSize)
                .ToList();

            foreach (var activity in lost)
            {
                try
                {
                    if (CallEvidenceRunner.EnsureMissingRecordingTask(db, activity,
                            () => Texts.Format(App.Translations.Calls.WhyHoursAfterEnd, RecordingRecoveryToHours)))
                        App.Log.Warning($"FlagRecordingsThatWillNotArrive: '{activity.Name}' (id={activity.Id}, "
                            + $"planned {activity.PlannedTo:dd.MM. HH:mm}, VoipCallId='{activity.VoipCallId}') — "
                            + "no recording and no evidence after the recovery window; task created for the rep.");
                }
                catch (Exception ex)
                {
                    App.Log.Error($"FlagRecordingsThatWillNotArrive: '{activity.Name}' failed", ex);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log.Error("FlagRecordingsThatWillNotArrive failed", ex);
        }
    }

    public static void RecoverStuckActivities(AppDatabase db)
    {

        RecoverMissingRecordings(db);
        ReconcileMissingRecordingsWithOdorik(db);
        FlagRecordingsThatWillNotArrive(db);

        var now = DateTime.Now;
        var staleBefore = now.AddMinutes(-ActivityStatus.AiStaleAfterMinutes);
        var retryBefore = now.AddMinutes(-RecoveryRetryAfterMinutes);

        var orphanFrom = now.AddDays(-2);
        var candidates = db.ActivitySet
            .Where(a => a.ActivityState != ActivityState.CANCEL
                        && (a.WaitingForPreviousActivity
                            || (a.AiStart != null && a.AiStop == null)
                            || ((a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                                && a.DefaultActivity != null
                                && a.DateCreated >= orphanFrom && a.DateCreated <= staleBefore
                                && (a.ActivitySummary == null || a.ActivitySummary == "")
                                && (a.ErrorMessage == null || a.ErrorMessage == "")
                                && a.AiStart == null)))

            .ToArray()

            .Select(a => new { Activity = a, Spent = EngineQueue.AttemptsOf(db, a) })

            .Where(x => x.Spent.Attempts < MaxRecoveryAttemptsFor(x.Activity))

            .Where(x => !IsPermanentFailure(x.Activity.ErrorMessage))
            .Where(x => x.Spent.LastAt == null || x.Spent.LastAt <= retryBefore)
            .Where(x => IsStuck(db, x.Activity, staleBefore))

            .OrderBy(x => x.Spent.LastAt ?? DateTime.MinValue)
            .Take(RecoveryBatchSize)
            .ToList();

        if (candidates.Count == 0)
            return;

        App.Log.Info($"RecoverStuckActivities: {candidates.Count} stuck activities to queue.");

        foreach (var candidate in candidates)
        {
            var activity = candidate.Activity;
            var attempt = candidate.Spent.Attempts + 1;

            var deadRun = activity.AiStart != null && activity.AiStop == null && activity.AiStart <= staleBefore;
            if (deadRun)
            {
                activity.AiStart = null;
                activity.AiStop = null;
                db.SaveChangesWithoutEventPropagation();
            }

            var what = ChooseRecoveryStep(db, activity);
            var maxAttempts = MaxRecoveryAttemptsFor(activity);
            App.Log.Info($"RecoverStuckActivities: '{activity.Name}' (attempt {attempt}/{maxAttempts}, "
                + $"{(deadRun ? "unfinished AI run" : FailedOnTransientAiFault(activity) ? "failed on a transient AI fault" : "waiting for a previous activity that is already done")}) → {what}");

            try
            {
                switch (what)
                {
                    case "StepRunner":
                        EngineQueue.EnqueueStep(db, activity, attempts: attempt);
                        break;
                    case "Transcribe":
                        EngineQueue.EnqueueAudio(db, activity, EngineQueue.OpTranscribe, attempts: attempt);
                        break;
                    case "Summarize":
                        EngineQueue.EnqueueAudio(db, activity, EngineQueue.OpCallSummary, attempts: attempt);
                        break;
                    case "Nothing":
                        break;
                    default:
                        EngineQueue.EnqueueDescribe(db, activity, EngineQueue.OpAiEnrichActivityDescription, attempt);
                        break;
                }

                if (attempt >= maxAttempts)
                {
                    App.Log.Error($"RecoverStuckActivities: '{activity.Name}' is on its last attempt ({maxAttempts}) — "
                        + "if this run does not finish it, human intervention is required (see the Engine page).");
                }
            }
            catch (Exception ex)
            {

                App.Log.Error($"RecoverStuckActivities: '{activity.Name}' failed during {what}", ex);
            }
        }
    }

    private static string ChooseRecoveryStep(AppDatabase db, Activity activity)
    {

        if (!StepRunner.IsPlainActivity(activity?.DefaultActivity))
            return "StepRunner";

        if (CallEvidenceRunner.IsCall(activity))
        {
            if (ActivityEvidence.HasAnyRecording(db, activity) && !ActivityEvidence.HasCallEvidence(db, activity))
                return "Transcribe";
            if (ActivityEvidence.HasCallEvidence(db, activity) && string.IsNullOrWhiteSpace(activity.ActivitySummary))
                return "Summarize";
        }

        if (activity.Type == ActivityType.Document)
            return "Nothing";

        return "AiEnrichActivityDescription";
    }
}
