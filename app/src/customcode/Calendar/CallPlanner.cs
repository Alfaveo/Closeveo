namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class CallPlanner
{
    public const int DefaultCallMinutes = 15;
    public const int GapMinutes = 5;
    public const int DefaultHoursFrom = 9;
    public const int DefaultHoursTo = 17;

    public static decimal TemplateDuration(DefaultActivity template) =>
        template != null && template.ExpectedDuration > 0 ? template.ExpectedDuration : 0;

    public static int MinutesOf(Activity call)
    {
        if (call.Duration > 0) return (int)Math.Ceiling(call.Duration);
        var fromTemplate = TemplateDuration(call.DefaultActivity);
        return fromTemplate > 0 ? (int)fromTemplate : DefaultCallMinutes;
    }

    public sealed class Interval
    {
        public DateTime Start;
        public DateTime End;
        public Interval(DateTime start, DateTime end) { Start = start; End = end; }
    }

    public sealed class CallToPlan
    {
        public Guid Id;
        public DateTime PlannedTo;
        public DateTime Created;
        public int Minutes;
    }

    public sealed class Assignment
    {
        public Guid Id;
        public DateTime Start;
        public DateTime End;
        public bool Moved;
    }

    public sealed class PlanResult
    {
        public List<Assignment> Planned = new List<Assignment>();
        public List<Guid> DidNotFit = new List<Guid>();
        public DateTime FirstDay;
        public DateTime SecondDay;
    }

    public static DateTime PlanFor(AppUser user, DateTime when)
    {
        List<int> off;
        try { off = user?.DaysOff?.Select(d => (int)d.IsoNumber).ToList(); }
        catch (Exception) { off = null; }
        return MoveOffDaysOff(when, off);
    }

    internal static DateTime MoveOffDaysOff(DateTime when, ICollection<int> daysOffIso)
    {
        if (daysOffIso == null || daysOffIso.Count == 0 || daysOffIso.Distinct().Count() >= 7)
            return when;
        var d = when;
        for (var i = 0; i < 7 && daysOffIso.Contains(Iso(d.DayOfWeek)); i++)
            d = d.AddDays(1);
        return d;
    }

    private static int Iso(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;

    public static bool IsWorkingDay(DateTime day) => day.DayOfWeek != DayOfWeek.Saturday && day.DayOfWeek != DayOfWeek.Sunday;

    public static DateTime NextWorkingDay(DateTime day)
    {
        var d = day.Date.AddDays(1);
        while (!IsWorkingDay(d)) d = d.AddDays(1);
        return d;
    }

    public static (DateTime First, DateTime Second) PlanningDays(DateTime now)
    {
        var first = IsWorkingDay(now.Date) ? now.Date : NextWorkingDay(now.Date);
        return (first, NextWorkingDay(first));
    }

    public static (int From, int To) CallingHours(AppUser owner)
    {
        var from = owner != null && owner.CallingHoursFrom > 0 ? (int)owner.CallingHoursFrom : DefaultHoursFrom;
        var to = owner != null && owner.CallingHoursTo > 0 ? (int)owner.CallingHoursTo : DefaultHoursTo;
        from = Math.Max(0, Math.Min(23, from));
        to = Math.Max(from + 1, Math.Min(24, to));
        return (from, to);
    }

    private static DateTime RoundUp(DateTime t, int minutes)
    {
        var step = TimeSpan.FromMinutes(minutes).Ticks;
        var ticks = (t.Ticks + step - 1) / step * step;
        return new DateTime(ticks, t.Kind);
    }

    public static PlanResult Plan(DateTime now, int hoursFrom, int hoursTo, IEnumerable<Interval> busy, IEnumerable<CallToPlan> calls)
    {
        var (first, second) = PlanningDays(now);
        var result = new PlanResult { FirstDay = first, SecondDay = second };
        var taken = (busy ?? Enumerable.Empty<Interval>()).Where(b => b.End > b.Start).Select(b => new Interval(b.Start, b.End)).ToList();
        var earliest = RoundUp(now, 5);

        DateTime WindowStart(DateTime day)
        {
            var s = day.AddHours(hoursFrom);
            return day == now.Date && earliest > s ? earliest : s;
        }
        DateTime WindowEnd(DateTime day) => day.AddHours(hoursTo);

        bool IsFree(DateTime start, DateTime end) =>
            taken.All(b => end.AddMinutes(GapMinutes) <= b.Start || start >= b.End.AddMinutes(GapMinutes));

        DateTime? FindSlot(DateTime day, int minutes)
        {
            var t = WindowStart(day);
            var end = WindowEnd(day);
            while (t.AddMinutes(minutes) <= end)
            {
                var slotEnd = t.AddMinutes(minutes);
                var blocker = taken
                    .Where(b => !(slotEnd.AddMinutes(GapMinutes) <= b.Start || t >= b.End.AddMinutes(GapMinutes)))
                    .OrderBy(b => b.End)
                    .FirstOrDefault();
                if (blocker == null) return t;

                var next = RoundUp(blocker.End.AddMinutes(GapMinutes), 5);
                t = next > t ? next : t.AddMinutes(5);
            }
            return null;
        }

        DateTime DayOf(CallToPlan c) => c.PlannedTo.Date <= first ? first : second;

        var ordered = (calls ?? Enumerable.Empty<CallToPlan>())
            .Where(c => c.PlannedTo.Date <= second)
            .OrderBy(c => c.PlannedTo < now ? 0 : 1)
            .ThenBy(c => c.PlannedTo)
            .ThenBy(c => c.Created)
            .ToList();

        var rest = new List<CallToPlan>();
        foreach (var c in ordered)
        {
            var minutes = Math.Max(1, c.Minutes);
            var end = c.PlannedTo.AddMinutes(minutes);
            var day = DayOf(c);
            var keeps = c.PlannedTo >= earliest && c.PlannedTo.Date == day
                && c.PlannedTo >= WindowStart(day) && end <= WindowEnd(day) && IsFree(c.PlannedTo, end);
            if (keeps)
            {
                taken.Add(new Interval(c.PlannedTo, end));
                result.Planned.Add(new Assignment { Id = c.Id, Start = c.PlannedTo, End = end, Moved = false });
            }
            else
            {
                rest.Add(c);
            }
        }

        foreach (var c in rest)
        {
            var minutes = Math.Max(1, c.Minutes);
            var day = DayOf(c);
            var slot = FindSlot(day, minutes);
            if (slot == null && day == first)
                slot = FindSlot(second, minutes);
            if (slot == null)
            {
                result.DidNotFit.Add(c.Id);
                continue;
            }
            var end = slot.Value.AddMinutes(minutes);
            taken.Add(new Interval(slot.Value, end));
            result.Planned.Add(new Assignment { Id = c.Id, Start = slot.Value, End = end, Moved = true });
        }

        return result;
    }

    public static bool IsMovable(Activity call) =>
        call.AutoScheduled || NextMeetingDate.PlanIsStillAutomatic(call);

    public sealed class Outcome
    {
        public bool Success;
        public string Message;
    }

    public static Outcome PlanMyCalls(AppDatabase db, AppUser owner, Jetveo.Runtime.Api.Data.BusinessUser actor)
    {
        if (owner == null)
            return new Outcome { Success = false, Message = App.Translations.Calls.PlanNoUser };

        var provider = CalendarConnection.ProviderFor(owner);
        if (provider == null)
            return new Outcome { Success = false, Message = CalendarConnection.WhyNotConnected(owner) ?? App.Translations.Calls.PlanNoCalendar };
        if (!CalendarConnection.OutboundEnabled(provider.Provider))
            return new Outcome { Success = false, Message = Texts.Format(App.Translations.Calls.PlanWritingOff, CalendarConnection.OutboundSwitchName(provider.Provider)) };

        var now = DateTime.Now;
        var (first, second) = PlanningDays(now);
        var (hoursFrom, hoursTo) = CallingHours(owner);
        var windowEnd = second.AddDays(1);

        var open = db.ActivitySet
            .Where(a => a.AssignedTo == owner && a.ActivityState == ActivityState.NEW
                && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
                && a.PlannedTo.HasValue && a.PlannedTo.Value < windowEnd)
            .ToList();

        var calls = open.Where(a => a.Type == ActivityType.PhoneCall && !CalendarSync.IsCustomerBooking(a)).ToList();
        var movable = calls.Where(IsMovable).ToList();
        var movableEvents = new HashSet<string>(movable
            .Where(a => !string.IsNullOrWhiteSpace(a.MeetingExternalEventId))
            .Select(a => a.MeetingExternalEventId));

        var events = provider.ListEvents(db, owner, first, windowEnd, out var readError);
        if (events == null)
            return new Outcome { Success = false, Message = Texts.Format(App.Translations.Calls.PlanCalendarUnreadable, readError) };

        var busy = new List<Interval>();
        foreach (var e in events)
        {
            if (e.IsFree || e.IsCancelled || e.SelfDeclined) continue;
            if (e.ExternalEventId != null && movableEvents.Contains(e.ExternalEventId)) continue;
            busy.Add(e.IsAllDay ? new Interval(e.Start.Date, e.End.Date > e.Start.Date ? e.End.Date : e.Start.Date.AddDays(1)) : new Interval(e.Start, e.End));
        }

        foreach (var a in open.Where(a => !movable.Contains(a) && a.PlannedTo.Value >= first))
        {
            var minutes = a.Type == ActivityType.PhoneCall ? MinutesOf(a) : (a.Duration > 0 ? (int)a.Duration : 30);
            busy.Add(new Interval(a.PlannedTo.Value, a.PlannedEnd ?? a.PlannedTo.Value.AddMinutes(minutes)));
        }

        var plan = Plan(now, hoursFrom, hoursTo, busy, movable.Select(a => new CallToPlan
        {
            Id = a.Id,
            PlannedTo = a.PlannedTo.Value,
            Created = a.DateCreated,
            Minutes = MinutesOf(a),
        }));

        var byId = movable.ToDictionary(a => a.Id);
        foreach (var p in plan.Planned.Where(p => p.Moved))
        {
            var a = byId[p.Id];
            a.PlannedTo = p.Start;
            a.PlannedEnd = p.End;
            a.Duration = (decimal)(p.End - p.Start).TotalMinutes;
            a.AutoScheduled = true;
        }

        db.SaveChangesWithoutEventPropagation();

        var sent = 0;
        var failed = new List<string>();
        foreach (var a in calls.Where(a => a.PlannedTo.HasValue && a.PlannedTo.Value >= now && a.PlannedTo.Value < windowEnd))
        {
            if (!CalendarPushStatus.CanSend(a)) continue;
            var result = EngineQueue.Track(db, EngineQueue.KindSync, EngineQueue.CmdCalendarPush,
                () => CalendarSync.Push(db, a, actor), a, succeeded: r => r.Success, describe: r => r.Message);
            if (result.Success) sent++;
            else failed.Add($"{a.Name}: {result.Message}");
        }

        var onFirst = plan.Planned.Count(p => p.Start.Date == first);
        var onSecond = plan.Planned.Count(p => p.Start.Date == second);
        var message = Texts.Format(App.Translations.Calls.PlanPlanned, onFirst, $"{first:yyyy-MM-dd}", onSecond, $"{second:yyyy-MM-dd}")
            + (plan.DidNotFit.Count > 0 ? Texts.Format(App.Translations.Calls.PlanDidNotFit, plan.DidNotFit.Count) : "")
            + ". " + Texts.Format(App.Translations.Calls.PlanRemindersSent, sent)
            + (failed.Count > 0 ? " " + Texts.Format(App.Translations.Calls.PlanNotSent, string.Join("; ", failed)) : "");
        App.Log.Info($"CallPlanner({owner.Name}): {message}");
        return new Outcome { Success = failed.Count == 0, Message = message };
    }

    public static bool ForgetAutoScheduleOnManualMove(Activity activity, Jetveo.Runtime.Api.Data.BusinessUser actor)
    {
        if (activity == null || !activity.AutoScheduled || actor == null) return false;
        if (actor.Type == Jetveo.Runtime.Api.Data.BusinessUserType.TechnicalUser) return false;
        if (!CalendarPushStatus.HasEvent(activity) || !activity.PlannedTo.HasValue) return false;
        if (CalendarPushStatus.TimeOf(CalendarSync.ComputeStamp(activity)) == CalendarPushStatus.TimeOf(activity.MeetingSyncStamp)) return false;
        activity.AutoScheduled = false;
        return true;
    }
}
