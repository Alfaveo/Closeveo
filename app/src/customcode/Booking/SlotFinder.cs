namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class SlotFinder
{
    public const string DefaultZoneId = "Europe/Prague";

    private const int MinStepMinutes = 5;
    private const int MaxRangeDays = 120;
    private const int DefaultDurationMinutes = 30;
    private const int DefaultMaxDaysAhead = 30;
    private const int MaxBufferMinutes = 7 * 24 * 60;
    private const int MinutesPerDay = 24 * 60;

    public sealed class Window
    {
        public int IsoDay;
        public int FromMinute;
        public int ToMinute;
    }

    public sealed class Busy
    {
        public DateTime StartUtc;
        public DateTime EndUtc;
        public string Label;
        public Busy(DateTime startUtc, DateTime endUtc) { StartUtc = startUtc; EndUtc = endUtc; }
    }

    public sealed class Request
    {
        public DateTime NowUtc;
        public TimeZoneInfo HostZone;
        public List<Window> Availability;
        public List<Busy> Busy;
        public List<DateTime> BookedStartsUtc;
        public int DurationMinutes;
        public int SlotStepMinutes;
        public int BufferBeforeMinutes;
        public int BufferAfterMinutes;
        public int MinNoticeMinutes;
        public int MaxDaysAhead;
        public int DailyLimit;
    }

    public static List<DateTime> Find(Request r, DateTime fromUtc, DateTime toUtc)
    {
        var result = new List<DateTime>();
        if (r == null || r.Availability == null || r.Availability.Count == 0) return result;

        var zone = r.HostZone ?? Zone(null);
        var now = AsUtc(r.NowUtc);
        var duration = r.DurationMinutes > 0 ? r.DurationMinutes : DefaultDurationMinutes;
        if (duration > MinutesPerDay) return result;
        var step = Math.Max(MinStepMinutes, r.SlotStepMinutes > 0 ? r.SlotStepMinutes : duration);
        var bufferBefore = Clamp(r.BufferBeforeMinutes, 0, MaxBufferMinutes);
        var bufferAfter = Clamp(r.BufferAfterMinutes, 0, MaxBufferMinutes);
        var maxDaysAhead = r.MaxDaysAhead > 0 ? r.MaxDaysAhead : DefaultMaxDaysAhead;

        var earliest = AddMinutesSafe(now, Math.Max(0, r.MinNoticeMinutes));
        var lower = Later(AsUtc(fromUtc), earliest);
        var upper = AsUtc(toUtc);
        if (upper <= lower) return result;

        if (lower > DateTime.MaxValue.AddDays(-MaxRangeDays - 10) || lower < DateTime.MinValue.AddDays(10)) return result;
        if (upper - lower > TimeSpan.FromDays(MaxRangeDays)) upper = lower.AddDays(MaxRangeDays);

        var today = TimeZoneInfo.ConvertTimeFromUtc(now, zone).Date;
        var lastDay = today > DateTime.MaxValue.Date.AddDays(-maxDaysAhead) ? DateTime.MaxValue.Date : today.AddDays(maxDaysAhead);

        var firstWalked = TimeZoneInfo.ConvertTimeFromUtc(lower, zone).Date.AddDays(-1);
        var lastWalked = TimeZoneInfo.ConvertTimeFromUtc(upper, zone).Date.AddDays(1);
        if (lastWalked > lastDay) lastWalked = lastDay;

        var windowsByDay = new Dictionary<int, List<Window>>();
        foreach (var w in r.Availability)
        {
            if (w == null) continue;
            if (!windowsByDay.TryGetValue(w.IsoDay, out var list)) windowsByDay[w.IsoDay] = list = new List<Window>();
            list.Add(w);
        }

        var bookedPerDay = new Dictionary<DateTime, int>();
        if (r.DailyLimit > 0 && r.BookedStartsUtc != null)
        {
            foreach (var booked in r.BookedStartsUtc)
            {
                var day = TimeZoneInfo.ConvertTimeFromUtc(AsUtc(booked), zone).Date;
                bookedPerDay[day] = bookedPerDay.TryGetValue(day, out var count) ? count + 1 : 1;
            }
        }

        var busy = MergeBusy(r.Busy);
        var seen = new HashSet<DateTime>();

        for (var day = firstWalked; day <= lastWalked; day = day.AddDays(1))
        {
            if (!windowsByDay.TryGetValue(Iso(day.DayOfWeek), out var windows)) continue;
            if (r.DailyLimit > 0 && bookedPerDay.TryGetValue(day, out var taken) && taken >= r.DailyLimit) continue;

            foreach (var w in windows)
            {
                var from = Math.Max(0, w.FromMinute);
                var to = Math.Min(MinutesPerDay, w.ToMinute);
                for (var minute = from; minute + duration <= to; minute += step)
                {

                    var local = DateTime.SpecifyKind(day.AddMinutes(minute), DateTimeKind.Unspecified);
                    if (zone.IsInvalidTime(local)) continue;
                    var start = TimeZoneInfo.ConvertTimeToUtc(local, zone);
                    if (start < lower || start >= upper) continue;
                    if (!IsFree(busy, start.AddMinutes(-bufferBefore), start.AddMinutes(duration + bufferAfter))) continue;
                    if (seen.Add(start)) result.Add(start);
                }
            }
        }

        result.Sort();
        return result;
    }

    public static bool IsBookable(Request r, DateTime startUtc)
    {
        var start = AsUtc(startUtc);
        if (start >= DateTime.MaxValue.AddDays(-1)) return false;

        return Find(r, start, start.AddTicks(1)).Contains(start);
    }

    public static SortedDictionary<DateTime, List<DateTime>> ByLocalDay(IEnumerable<DateTime> slotsUtc, TimeZoneInfo visitorZone)
    {
        var days = new SortedDictionary<DateTime, List<DateTime>>();
        if (slotsUtc == null) return days;
        var zone = visitorZone ?? Zone(null);
        foreach (var slot in slotsUtc.Select(AsUtc).Distinct().OrderBy(s => s))
        {
            var key = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(slot, zone).Date, DateTimeKind.Unspecified);
            if (!days.TryGetValue(key, out var list)) days[key] = list = new List<DateTime>();
            list.Add(slot);
        }
        return days;
    }

    public static TimeZoneInfo Zone(string id, TimeZoneInfo fallback = null)
    {
        var found = TryZone(id);
        if (found != null) return found;
        if (fallback != null) return fallback;

        return TryZone(DefaultZoneId) ?? TryZone("Central Europe Standard Time") ?? TimeZoneInfo.Utc;
    }

    private static TimeZoneInfo TryZone(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
        catch (Exception) { return null; }
    }

    public static List<Window> DefaultAvailability(ICollection<int> daysOffIso, int hoursFrom, int hoursTo)
    {
        if (hoursFrom < 0 || hoursTo > 24 || hoursFrom >= hoursTo)
        {
            hoursFrom = 9;
            hoursTo = 17;
        }
        var windows = new List<Window>();
        for (var iso = 1; iso <= 7; iso++)
        {
            if (daysOffIso != null && daysOffIso.Contains(iso)) continue;
            windows.Add(new Window { IsoDay = iso, FromMinute = hoursFrom * 60, ToMinute = hoursTo * 60 });
        }
        return windows;
    }

    public static int ParseMinutes(string text)
    {
        if (text == null) return -1;
        var t = text.Trim();
        var colon = t.IndexOf(':');

        if (colon < 1 || colon > 2 || t.Length != colon + 3) return -1;
        var hours = 0;
        for (var i = 0; i < colon; i++)
        {
            if (t[i] < '0' || t[i] > '9') return -1;
            hours = hours * 10 + (t[i] - '0');
        }
        var minutes = 0;
        for (var i = colon + 1; i < t.Length; i++)
        {
            if (t[i] < '0' || t[i] > '9') return -1;
            minutes = minutes * 10 + (t[i] - '0');
        }
        if (minutes > 59 || hours > 24 || (hours == 24 && minutes != 0)) return -1;
        return hours * 60 + minutes;
    }

    public static string FormatMinutes(int minutes)
    {
        var m = Clamp(minutes, 0, MinutesPerDay);
        return Two(m / 60) + ":" + Two(m % 60);
    }

    private static string Two(int n) => n < 10 ? "0" + (char)('0' + n) : "" + (char)('0' + n / 10) + (char)('0' + n % 10);

    private static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

    private static int Iso(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime AsUtc(DateTime t) =>
        t.Kind == DateTimeKind.Utc ? t
        : t.Kind == DateTimeKind.Local ? t.ToUniversalTime()
        : DateTime.SpecifyKind(t, DateTimeKind.Utc);

    private static DateTime AddMinutesSafe(DateTime t, int minutes)
    {
        var span = TimeSpan.FromMinutes(minutes);
        return t > DateTime.MaxValue - span ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) : t + span;
    }

    private static List<Busy> MergeBusy(List<Busy> busy)
    {
        var merged = new List<Busy>();
        if (busy == null) return merged;
        var sorted = busy
            .Where(b => b != null)
            .Select(b => new Busy(AsUtc(b.StartUtc), AsUtc(b.EndUtc)))
            .Where(b => b.EndUtc > b.StartUtc)
            .OrderBy(b => b.StartUtc);
        foreach (var b in sorted)
        {
            var last = merged.Count > 0 ? merged[merged.Count - 1] : null;
            if (last != null && b.StartUtc <= last.EndUtc)
            {
                if (b.EndUtc > last.EndUtc) last.EndUtc = b.EndUtc;
            }
            else
            {
                merged.Add(b);
            }
        }
        return merged;
    }

    private static bool IsFree(List<Busy> merged, DateTime start, DateTime end)
    {

        int lo = 0, hi = merged.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (merged[mid].EndUtc > start) hi = mid;
            else lo = mid + 1;
        }
        return lo == merged.Count || merged[lo].StartUtc >= end;
    }
}
