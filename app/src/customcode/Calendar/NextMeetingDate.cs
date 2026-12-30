namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class NextMeetingDate
{

    internal const string NextMeetingDateOutputContract =
        "OUTPUT FORMAT - return ONLY a JSON object, no other text, no code fences:\n"
        + "{\"nextMeetingAt\": \"2026-06-15T08:00\", \"hasTime\": true, \"quote\": \"the sentence the date comes from\"}\n"
        + "nextMeetingAt is ISO 8601 local time. When only the day is known, use \"2026-06-15\" and hasTime false. "
        + "When the customer named only a time of day and no day (\"call me at noon\", \"call me at this time\"), return "
        + "{\"nextMeetingAt\": \"\", \"timeOnly\": \"12:00\", \"quote\": \"...\"}; \"this time\" is the time of the call given above. "
        + "When no next meeting was agreed, return {\"nextMeetingAt\": \"\", \"hasTime\": false, \"quote\": \"\"}.";

    private static readonly TimeSpan DefaultMeetingTime = new TimeSpan(9, 0, 0);

    private static readonly TimeSpan EarliestKeptHour = new TimeSpan(7, 0, 0);

    private static readonly TimeSpan LatestKeptHour = new TimeSpan(19, 0, 0);

    internal static bool ApplyAgreedNextMeetingDate(AppDatabase db, Activity activity, Activity prev)
    {
        if (activity == null || prev == null || ActivityUtils.IsCancelled(activity))
            return false;

        if (activity.Type != ActivityType.PhoneCall && activity.Type != ActivityType.Meeting)
            return false;

        if (!string.IsNullOrWhiteSpace(activity.MeetingCalendarId)
            || !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
        {
            App.Log.Info($"NextMeetingDate: '{activity.Name}' keeps its booked time {activity.PlannedTo:yyyy-MM-dd HH:mm} "
                + "(calendar booking / external event) — the date from the call is not applied.");
            return false;
        }

        if (!PlanIsStillAutomatic(activity))
        {
            App.Log.Info($"NextMeetingDate: '{activity.Name}' already has a set date {activity.PlannedTo:yyyy-MM-dd HH:mm} "
                + "(not the automatic plan) — the call is not asked again.");
            return false;
        }

        string raw;
        try
        {
            var setting = PromptLookup.Require(db, DefaultPromptFor.NEXT_MEETING_DATE, null, "the date of the next meeting");

            var today = DateTime.Now;

            var callAt = prev.PlannedTo ?? prev.DateCreated;
            var input = $"Today is {today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)} "
                + $"({today.ToString("dddd", System.Globalization.CultureInfo.InvariantCulture)}), now {today.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}. "
                + $"The call took place at {callAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}.\n\n"
                + ActivityAi.BuildActivityInput(db, prev);

            raw = ActivityAi.RunAiTracked(db, activity, () =>
                ActivityAi.RunPrompt(db, setting, input, NextMeetingDateOutputContract, "the date of the next meeting"));
        }
        catch (Exception ex)
        {
            App.Log.Error($"NextMeetingDate: '{activity.Name}' ← '{prev.Name}' — the model call failed; "
                + $"keeping the planned date {activity.PlannedTo:yyyy-MM-dd HH:mm}.", ex);
            return false;
        }

        var planned = activity.PlannedTo;
        var resolved = ResolveAgreedDate(raw, planned, DateTime.Now, out var reason);
        bool changed = resolved.HasValue && resolved != planned;

        App.Log.Info($"NextMeetingDate: '{activity.Name}' ← '{prev.Name}': raw='{ActivityUtils.Truncate((raw ?? "").Trim(), 200)}' → "
            + (changed ? $"{resolved:yyyy-MM-dd HH:mm} ({reason})" : $"kept plan {planned:yyyy-MM-dd HH:mm} ({reason})"));

        if (!changed)
            return false;

        ShiftPlannedEnd(activity, planned, resolved.Value);
        activity.PlannedTo = resolved;
        return true;
    }

    internal static DateTime? ResolveAgreedDate(string raw, DateTime? planned, DateTime now, out string reason)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            reason = "empty answer";
            return planned;
        }

        string value;
        bool? hasTimeFlag = null;
        var json = ActivityUtils.ParseJsonObject(text);
        if (json != null)
        {
            value = FirstValue(json, "nextMeetingAt", "next_meeting_at", "date", "dateTime") ?? "";
            var flag = FirstValue(json, "hasTime", "has_time");
            if (flag != null && bool.TryParse(flag, out var parsedFlag))
                hasTimeFlag = parsedFlag;

            var timeOnly = FirstValue(json, "timeOnly", "time_only", "time");
            if (string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(timeOnly)
                && TimeSpan.TryParse(timeOnly.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var time)
                && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
            {
                var onDay = (planned ?? now).Date + time;
                if (onDay < now)
                    onDay = onDay.AddDays(1);
                reason = "only a time named, on the planned day";
                return onDay;
            }
        }
        else
        {

            value = AiService.StripCodeFences(text).Trim().Trim('"', '\'', '`', '.', ' ');
        }

        value = value.Trim();
        if (value.Length == 0
            || value.Equals("null", StringComparison.OrdinalIgnoreCase)
            || value.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            reason = "no next meeting date in the call";
            return planned;
        }

        if (!DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AllowWhiteSpaces | System.Globalization.DateTimeStyles.AssumeLocal,
                out var parsed))
        {
            reason = $"'{value}' is not an ISO 8601 date";
            return planned;
        }
        if (parsed.Kind == DateTimeKind.Utc)
            parsed = parsed.ToLocalTime();

        bool hasTime = hasTimeFlag ?? LooksLikeDateWithTime(value);

        if (hasTime)
        {
            if (parsed < now)
            {
                reason = $"{parsed:yyyy-MM-dd HH:mm} is in the past";
                return planned;
            }
            reason = "agreed date and time";
            return parsed;
        }

        var day = parsed.Date;
        if (day < now.Date)
        {
            reason = $"{day:yyyy-MM-dd} is in the past";
            return planned;
        }

        var hour = planned.HasValue
            && planned.Value.TimeOfDay >= EarliestKeptHour
            && planned.Value.TimeOfDay <= LatestKeptHour
                ? planned.Value.TimeOfDay
                : DefaultMeetingTime;
        var combined = day + hour;

        if (combined < now)
        {
            var next = now.AddMinutes(30 - now.Minute % 30);
            combined = new DateTime(next.Year, next.Month, next.Day, next.Hour, next.Minute, 0);
        }

        reason = "agreed day, no time named — hour taken from the plan";
        return combined;
    }

    internal static bool PlanIsStillAutomatic(Activity activity)
    {
        if (activity?.PlannedTo == null)
            return true;

        var created = activity.DateCreated;
        if (created.Year < 2000)
            return true;

        var offset = activity?.DefaultActivity?.DaysOffset ?? 0;

        var expected = CallPlanner.PlanFor(activity.AssignedTo, created.AddDays(offset));
        return Math.Abs((activity.PlannedTo.Value - expected).TotalMinutes) <= 2;
    }

    private static string FirstValue(Dictionary<string, string> json, params string[] keys)
    {
        foreach (var key in keys)
            if (json.TryGetValue(key, out var exact) && exact != null)
                return exact;

        foreach (var kv in json)
            foreach (var key in keys)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;

        return null;
    }

    private static bool LooksLikeDateWithTime(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value ?? "", @"\d{1,2}:\d{2}");

    internal static void ShiftPlannedEnd(Activity activity, DateTime? oldStart, DateTime newStart)
    {
        if (activity == null)
            return;

        if (activity.PlannedEnd.HasValue && oldStart.HasValue && activity.PlannedEnd.Value > oldStart.Value)
        {
            activity.PlannedEnd = newStart + (activity.PlannedEnd.Value - oldStart.Value);
            return;
        }

        if (activity.Duration > 0)
            activity.PlannedEnd = newStart.AddMinutes((double)activity.Duration);
        else if (activity.PlannedEnd.HasValue && activity.PlannedEnd.Value <= newStart)
            activity.PlannedEnd = null;
    }

    internal static void RefreshFollowUpDatesFromEvidence(AppDatabase db, Activity root)
    {
        if (root == null || ActivityUtils.IsCancelled(root) || !ActivityEvidence.HasCallEvidence(db, root))
            return;

        var children = db.ActivitySet
            .Where(a => a.PreviousActivity == root
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                && !a.WaitingForPreviousActivity
                && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting))
            .ToList();

        var changed = 0;
        var moved = new List<Activity>();
        foreach (var child in children)
        {
            var da = child?.DefaultActivity;
            if (!StepRunner.IsPlainActivity(da))
                continue;
            if (!PlanIsStillAutomatic(child))
                continue;

            try
            {
                if (ApplyAgreedNextMeetingDate(db, child, root))
                {
                    changed++;
                    moved.Add(child);
                }
            }
            catch (Exception ex)
            {
                App.Log.Error($"RefreshFollowUpDatesFromEvidence: '{child.Name}' — failed, the plan stays.", ex);
            }
        }

        if (changed > 0)
        {
            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"RefreshFollowUpDatesFromEvidence: '{root.Name}' — {changed} follow-up date(s) moved to the time agreed on the call.");
        }

        foreach (var meeting in moved)
        {
            try
            {
                ActivityIntake.PrepareInvitation(db, meeting, ActivityUtils.SafeAssignedTo(meeting));
            }
            catch (Exception ex)
            {
                App.Log.Warning($"RefreshFollowUpDatesFromEvidence: the invitation of '{meeting.Name}' was not prepared ({ex.Message}); the Prepare invitation button does it.");
            }
        }
    }
}
