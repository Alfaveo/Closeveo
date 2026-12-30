namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class AiOwnership
{

    public const int AbandonedAfterMinutes = 30;

    public const int SweepBatchSize = 50;

    public static bool IsOpen(ActivityState state)
        => state == ActivityState.NEW || state == ActivityState.AI;

    internal static bool NeedsAiAtBirth(AppDatabase db, Activity activity)
    {
        var da = activity?.DefaultActivity;
        if (da == null)
            return false;

        if (StepRunner.IsSystemStep(activity, da))
            return false;

        if (!StepRunner.IsPlainActivity(da))
        {

            var op = da.StepOperation;
            return StepRunner.IsRunnable(op) && op != StepOperation.API_CALL;
        }

        if (PromptLookup.Live(da.InputPrompt) == null)
            return false;

        if (activity.Type == ActivityType.OutgoingEmail)
            return true;
        if (activity.Type == ActivityType.IncomingEmail)
            return false;

        return !string.IsNullOrWhiteSpace(da.Description) && EngineQueue.DescribeOperationFor(activity) != null;
    }

    internal static void ApplyBirthState(AppDatabase db, Activity activity, DefaultActivity template)
    {
        if (activity == null)
            return;

        var state = template?.DefaultActivityState;
        if (state == null || state == ActivityState.SEND || state == ActivityState.AI)
            state = ActivityState.NEW;
        if (state == ActivityState.NEW && NeedsAiAtBirth(db, activity))
            state = ActivityState.AI;
        activity.ActivityState = state;
    }

    internal static bool Release(AppDatabase db, Activity activity, string reason, bool save = true)
    {
        if (db == null || activity == null || activity.ActivityState != ActivityState.AI)
            return false;

        try
        {
            var id = activity.Id;
            if (!db.ActivitySet.Any(a => a.Id == id && a.ActivityState == ActivityState.AI))
                return false;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"AiOwnership: the state of '{activity.Name}' could not be re-read ({ex.Message}); handing it over by this instance.");
        }

        if (!activity.CanChangeState(ActivityState.NEW))
        {
            App.Log.Error($"AiOwnership: '{activity.Name}' cannot move from AI to NEW - the transition is missing in the designer.", null);
            return false;
        }

        activity.ActivityState = ActivityState.NEW;
        App.Log.Info($"AiOwnership: '{activity.Name}' handed over to the rep - {reason}.");

        ActivityIntake.RunBirthSideEffects(db, activity, allowAutoSend: StepRunner.IsPlainActivity(activity.DefaultActivity));

        if (save)
        {
            try
            {
                db.SaveChangesWithoutEventPropagation();
            }
            catch (Exception ex)
            {
                App.Log.Error($"AiOwnership: the hand-over of '{activity.Name}' could not be saved", ex);
                return false;
            }
        }
        return true;
    }

    internal static string AbandonedNotice => App.Translations.Engine.AbandonedNotice;

    public static int ReleaseAbandoned(AppDatabase db)
    {
        if (db == null)
            return 0;

        var now = DateTime.Now;
        var before = now.AddMinutes(-AbandonedAfterMinutes);
        var staleBefore = now.AddMinutes(-ActivityStatus.AiStaleAfterMinutes);

        List<Activity> candidates;
        try
        {
            candidates = db.ActivitySet
                .Where(a => a.ActivityState == ActivityState.AI && a.DateCreated <= before)
                .OrderBy(a => a.DateCreated)
                .Take(SweepBatchSize)
                .ToList();
        }
        catch (Exception ex)
        {
            App.Log.Error("AiOwnership.ReleaseAbandoned: the AI activities could not be read", ex);
            return 0;
        }

        var released = 0;
        foreach (var a in candidates)
        {
            try
            {
                var owner = StillOwnedBy(db, a, now, staleBefore);
                if (owner != null)
                {
                    App.Log.Debug($"AiOwnership: '{a.Name}' stays in AI - {owner}.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(a.ErrorMessage))
                    a.ErrorMessage = $"{ActivityStatus.NoticeMarker} {Texts.In(a.Tenant ?? a.Deal?.Tenant, () => AbandonedNotice)}";
                if (Release(db, a, "nothing is working on it any more"))
                    released++;
            }
            catch (Exception ex)
            {
                App.Log.Error($"AiOwnership.ReleaseAbandoned: '{a.Name}' could not be handed over", ex);
            }
        }

        if (released > 0)
            App.Log.Info($"AiOwnership.ReleaseAbandoned: {released} activit{(released == 1 ? "y" : "ies")} handed over to the rep.");
        return released;
    }

    internal static string StillOwnedBy(AppDatabase db, Activity a, DateTime now, DateTime staleBefore)
    {
        if (ActivityStatus.IsAiRunning(a))
            return "a model is running";
        if (EngineQueue.HasLiveRun(db, a))
            return "the engine is running it";
        var open = EngineQueue.DescribeOpenRun(db, a);
        if (open != null)
            return "the queue holds it: " + open;
        if (EngineQueue.RetryPending(EngineQueue.NewestRunOf(db, a), a, now))
            return "the tick retries a failed run";

        var stuck = ActivityRecovery.IsStuck(db, a, staleBefore);
        if (a.WaitingForPreviousActivity && !stuck)
            return "it waits for its source";

        if (stuck && ActivityRecovery.MaxRecoveryAttemptsFor(a) > EngineQueue.AttemptsOf(db, a).Attempts
            && !ActivityRecovery.IsPermanentFailure(a.ErrorMessage))
            return "the watchdog will try again";

        return null;
    }
}
