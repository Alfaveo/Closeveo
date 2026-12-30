namespace Closeveo;

using System;

public static class ReportPeriod
{

    public static readonly DateTime HistoryStart = new DateTime(2000, 1, 1);

    public static (DateTime From, DateTime To) Resolve(DateTime? from, DateTime? to, DateTime now)
    {
        DateTime start, end;
        if (!from.HasValue && !to.HasValue)
        {
            start = HistoryStart;
            end = EndOfDay(now);
        }
        else if (from.HasValue && !to.HasValue)
        {
            start = from.Value.Date;
            end = EndOfDay(start > now.Date ? start : now.Date);
        }
        else if (!from.HasValue)
        {
            end = EndOfDay(to.Value.Date);
            start = HistoryStart < end ? HistoryStart : to.Value.Date;
        }
        else
        {
            var a = from.Value.Date;
            var b = to.Value.Date;
            if (b < a) { var x = a; a = b; b = x; }
            start = a;
            end = EndOfDay(b);
        }
        return (start, end);
    }

    public static (DateTime From, DateTime To) Previous(DateTime from, DateTime to, DateTime now)
    {
        if (IsWholeHistory(from))
            return (from.AddTicks(-1), from.AddTicks(-1));
        var effectiveEnd = to;
        if (now >= from && now < to)
            effectiveEnd = now;
        var span = effectiveEnd - from;
        if (span < TimeSpan.Zero)
            span = TimeSpan.Zero;

        if (IsCalendarMonth(from, to))
        {
            var prevFrom = from.AddMonths(-1);
            var prevTo = prevFrom + span;
            var lastTick = from.AddTicks(-1);
            return (prevFrom, prevTo > lastTick ? lastTick : prevTo);
        }

        return (from - span - TimeSpan.FromTicks(1), from.AddTicks(-1));
    }

    public static (DateTime From, DateTime To) NextWeek(DateTime now)
    {
        var monday = WeekStart(now).AddDays(7);
        return (monday, monday.AddDays(7).AddTicks(-1));
    }

    public static (DateTime From, DateTime To) LastWeek(DateTime now)
    {
        var monday = WeekStart(now).AddDays(-7);
        return (monday, monday.AddDays(7).AddTicks(-1));
    }

    public static (DateTime From, DateTime To) Week(DateTime day)
    {
        var monday = WeekStart(day);
        return (monday, monday.AddDays(7).AddTicks(-1));
    }

    public static bool IsWholeHistory(DateTime from) => from <= HistoryStart;

    public static string Label(DateTime from, DateTime to)
    {
        var a = from.ToString("d.M.yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var b = to.ToString("d.M.yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return a == b ? a : a + " - " + b;
    }

    public static bool IsCalendarMonth(DateTime from, DateTime to)
        => from == MonthStart(from) && to == EndOfDay(MonthStart(from).AddMonths(1).AddDays(-1));

    private static DateTime MonthStart(DateTime d) => new DateTime(d.Year, d.Month, 1);

    private static DateTime WeekStart(DateTime d)
    {
        var offset = ((int)d.DayOfWeek + 6) % 7;
        return d.Date.AddDays(-offset);
    }

    private static DateTime EndOfDay(DateTime d) => d.Date.AddDays(1).AddTicks(-1);
}
