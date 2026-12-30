namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

public static class FreeTime
{
    private const int StepMinutes = 30;
    private const int DefaultMinutes = 30;
    private const int DaysSearched = 14;
    private const int DaysShown = 3;

    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<Guid, DateTime> Unreadable = new ConcurrentDictionary<Guid, DateTime>();

    public static int MinutesOf(DefaultActivity template)
    {
        var minutes = CallPlanner.TemplateDuration(template);
        return minutes > 0 ? (int)minutes : DefaultMinutes;
    }

    public static DateTime StartFor(AppDatabase db, DefaultActivity template, AppUser user)
    {
        var now = DateTime.Now;
        var offset = template != null && template.DaysOffset > 0 ? (int)template.DaysOffset : 0;
        var day = offset > 0 ? CallPlanner.PlanFor(user, now.Date.AddDays(offset).AddHours(9)) : now;
        if (template != null && template.Type != ActivityType.Meeting)
            return day;

        var free = Next(Read(db, user, out _), MinutesOf(template), day, 1);
        return free.Count > 0 ? free[0] : RoundUp(day, StepMinutes);
    }

    internal static DateTime StartOn(AppDatabase db, ActivityType type, AppUser user, DateTime? day, int minutes)
    {
        var now = DateTime.Now;
        var from = day.HasValue && day.Value.Date > now.Date ? day.Value.Date : now;
        if (type == ActivityType.Meeting)
        {
            var free = Next(Read(db, user, out _), minutes, from, 1);
            if (free.Count > 0)
                return free[0];
        }
        return from > now ? CallPlanner.PlanFor(user, from.AddHours(9)) : RoundUp(now, StepMinutes);
    }

    public static string Suggestions(AppDatabase db, AppUser user, DateTime start, DateTime end)
    {
        var request = Read(db, user, out var unread);
        if (unread)
            return App.Translations.ActivityUi.CalendarUnread;
        var free = PerDay(Next(request, Minutes(start, end), DateTime.Now, int.MaxValue).Where(t => t != start), DaysShown);
        return free.Count == 0 ? "" : Texts.Format(App.Translations.ActivityUi.OtherFreeTimes, ActivityUi.Join(free.Select(ActivityUi.When).ToArray()));
    }

    public static string Conflict(AppDatabase db, IBusinessContext ctx, AppUser user, DateTime start, DateTime end)
    {
        var request = Read(db, user, out _);
        if (request == null || end <= start)
            return "";
        var overlaps = Overlaps(request.Busy, PublicBooking.ToUtcTime(start), PublicBooking.ToUtcTime(end));
        if (overlaps.Count == 0)
            return "";

        var own = ctx?.User != null && user.Account == ctx.User;
        var what = string.Join(", ", overlaps.Select(b => Describe(b, own)));
        var text = Texts.Format(App.Translations.ActivityUi.TimeOverlaps, what);
        var free = Next(request, Minutes(start, end), start, 1);
        return free.Count == 0 ? text : text + " " + Texts.Format(App.Translations.ActivityUi.NearestFreeTime, ActivityUi.When(free[0]));
    }

    internal static List<SlotFinder.Busy> Overlaps(IEnumerable<SlotFinder.Busy> busy, DateTime startUtc, DateTime endUtc) =>
        (busy ?? Enumerable.Empty<SlotFinder.Busy>())
            .Where(b => b.StartUtc < endUtc && b.EndUtc > startUtc)
            .GroupBy(b => (b.StartUtc, b.EndUtc))
            .Select(g => g.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.Label)) ?? g.First())
            .OrderBy(b => b.StartUtc)
            .ToList();

    internal static List<DateTime> PerDay(IEnumerable<DateTime> times, int days) =>
        times.GroupBy(t => t.Date).OrderBy(g => g.Key).Take(days).Select(g => g.Min()).ToList();

    internal static DateTime RoundUp(DateTime t, int minutes)
    {
        var step = TimeSpan.FromMinutes(minutes).Ticks;
        return new DateTime((t.Ticks + step - 1) / step * step, t.Kind);
    }

    private static int Minutes(DateTime start, DateTime end) =>
        end > start && end - start <= TimeSpan.FromHours(12) ? (int)Math.Ceiling((end - start).TotalMinutes) : DefaultMinutes;

    private static string Describe(SlotFinder.Busy busy, bool own)
    {
        var from = PublicBooking.ToServerTime(busy.StartUtc);
        var to = PublicBooking.ToServerTime(busy.EndUtc);
        var times = from.ToShortTimeString() + " - " + to.ToShortTimeString();
        return own && !string.IsNullOrWhiteSpace(busy.Label)
            ? busy.Label.Trim() + " (" + times + ")"
            : Texts.Format(App.Translations.ActivityUi.TimeTaken, times);
    }

    private static List<DateTime> Next(SlotFinder.Request request, int minutes, DateTime from, int count)
    {
        if (request == null)
            return new List<DateTime>();
        request.DurationMinutes = minutes;
        request.SlotStepMinutes = StepMinutes;
        request.MinNoticeMinutes = 0;
        var fromUtc = PublicBooking.ToUtcTime(from);
        return SlotFinder.Find(request, fromUtc, fromUtc.AddDays(DaysSearched))
            .Take(count).Select(PublicBooking.ToServerTime).ToList();
    }

    private static SlotFinder.Request Read(AppDatabase db, AppUser user, out bool unread)
    {
        unread = false;
        if (db == null || user == null)
            return null;
        if (Unreadable.TryGetValue(user.Id, out var failed) && DateTime.UtcNow - failed < RetryAfter)
        {
            unread = true;
            return null;
        }
        try
        {
            var tenant = TenantConfig.AmbientTenant(db) ?? user.HomeTenant;
            var request = PublicBooking.TimeOf(db, user, tenant, out var error);
            if (request != null)
            {
                Unreadable.TryRemove(user.Id, out _);
                return request;
            }
            App.Log.Warning($"FreeTime: the calendar of {user.Name} could not be read: {error}");
        }
        catch (Exception ex)
        {

            App.Log.Warning($"FreeTime: the free time of {user.Name} could not be worked out: {ex.Message}");
        }
        Unreadable[user.Id] = DateTime.UtcNow;
        unread = true;
        return null;
    }
}
