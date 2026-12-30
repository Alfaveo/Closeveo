namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class NumberSeriesService
{
    public const string Deal = "DEAL";
    public const string Document = "DOCUMENT";

    public static NumberSeries Find(AppDatabase db, Tenant tenant, string docType)
    {
        if (db == null || tenant == null || string.IsNullOrWhiteSpace(docType))
            return null;
        var type = docType.Trim().ToUpperInvariant();
        return db.NumberSeriesSet.FirstOrDefault(s => s.Tenant == tenant && s.DocType == type);
    }

    public static string Next(AppDatabase db, Tenant tenant, string docType, Func<string> legacy, DateTime? date = null)
    {
        var series = Find(db, tenant, docType);
        if (series == null)
            return legacy();
        var when = date ?? DateTime.Today;
        CatchUp(db, tenant, series);
        var seq = Advance(series, when);
        return Format(series.Pattern, series.Prefix, seq, when, tenant.Code);
    }

    public static string NextDealNumber(Deal deal, AppDatabase db, Jetveo.Runtime.Api.Data.IBusinessContext ctx)
    {
        Tenant tenant = null;
        try { tenant = deal?.Tenant ?? TenantContext.ForNew(db, ctx); } catch (Exception) { }
        return Next(db, tenant, Deal, () => LegacyDealNumber(db));
    }

    public static string LegacyDealNumber(AppDatabase db)
        => db.DealSet.Any() ? "AV" + DateTime.Today.Month.ToString() + db.DealSet.Count().ToString() : "AV" + DateTime.Today.Month + "0";

    public static long Advance(NumberSeries series, DateTime when)
    {
        lock (Gate)
        {
            if (series.YearReset && series.LastYear != when.Year)
                series.Counter = 0;
            if (Issued.TryGetValue(series.Id, out var last) && (!series.YearReset || last.Year == when.Year) && last.Counter > series.Counter)
                series.Counter = last.Counter;
            series.LastYear = when.Year;
            series.Counter += 1;
            Issued[series.Id] = (when.Year, series.Counter);
            return series.Counter;
        }
    }

    private static void CatchUp(AppDatabase db, Tenant tenant, NumberSeries series)
    {
        lock (Gate)
        {
            if (Checked.Contains(series.Id)) return;
        }
        foreach (var number in NumbersOf(db, tenant, series.DocType))
        {
            if (!TryParse(series, number, tenant.Code, out var year, out var seq)) continue;
            if (year == null && series.YearReset) continue;
            RaiseTo(series, year ?? (int)series.LastYear, seq);
        }
        lock (Gate)
        {
            Checked.Add(series.Id);
        }
    }

    private static List<string> NumbersOf(AppDatabase db, Tenant tenant, string docType)
    {
        switch (docType)
        {
            case Deal: return db.DealSet.Where(d => d.Tenant == tenant).Select(x => x.DealNumber).ToList();
            case Document: return db.GeneratedDocumentSet.Where(g => g.Tenant == tenant).Select(x => x.DocumentNumber).ToList();
            default: return new List<string>();
        }
    }

    private static readonly HashSet<Guid> Checked = new HashSet<Guid>();
    private static readonly object Gate = new object();
    private static readonly Dictionary<Guid, (int Year, long Counter)> Issued = new Dictionary<Guid, (int Year, long Counter)>();

    private static readonly Regex Token = new Regex(@"\{(prefix|yyyy|yy|mm|seq(?::(\d+))?|tenant)\}", RegexOptions.IgnoreCase);

    public static string Format(string pattern, string prefix, long seq, DateTime when, string tenantCode = "")
    {
        var p = string.IsNullOrWhiteSpace(pattern) ? "{prefix}{yy}{seq:5}" : pattern;
        return Token.Replace(p, m =>
        {
            switch (m.Groups[1].Value.ToLowerInvariant())
            {
                case "prefix": return prefix ?? "";
                case "yyyy": return when.Year.ToString("0000");
                case "yy": return (when.Year % 100).ToString("00");
                case "mm": return when.Month.ToString("00");
                case "tenant": return tenantCode ?? "";
                default:
                    var width = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
                    return width > 0 ? seq.ToString(new string('0', width)) : seq.ToString();
            }
        });
    }

    public static bool TryParse(NumberSeries series, string number, string tenantCode, out int? year, out long seq)
    {
        year = null; seq = 0;
        if (series == null || string.IsNullOrWhiteSpace(number)) return false;
        var p = string.IsNullOrWhiteSpace(series.Pattern) ? "{prefix}{yy}{seq:5}" : series.Pattern;
        var rx = new StringBuilder("^");
        var at = 0;
        foreach (Match m in Token.Matches(p))
        {
            rx.Append(Regex.Escape(p.Substring(at, m.Index - at)));
            switch (m.Groups[1].Value.ToLowerInvariant())
            {
                case "prefix": rx.Append(Regex.Escape(series.Prefix ?? "")); break;
                case "yyyy": rx.Append("(?<yyyy>[0-9]{4})"); break;
                case "yy": rx.Append("(?<yy>[0-9]{2})"); break;
                case "mm": rx.Append("[0-9]{2}"); break;
                case "tenant": rx.Append(Regex.Escape(tenantCode ?? "")); break;
                default: rx.Append("(?<seq>[0-9]+)"); break;
            }
            at = m.Index + m.Length;
        }
        rx.Append(Regex.Escape(p.Substring(at))).Append("$");
        var hit = Regex.Match(number.Trim(), rx.ToString(), RegexOptions.IgnoreCase);
        if (!hit.Success || !hit.Groups["seq"].Success || !long.TryParse(hit.Groups["seq"].Value, out seq)) return false;
        if (hit.Groups["yyyy"].Success) year = int.Parse(hit.Groups["yyyy"].Value);
        else if (hit.Groups["yy"].Success) year = 2000 + int.Parse(hit.Groups["yy"].Value);
        return true;
    }

    public static void RaiseTo(NumberSeries series, int year, long seq)
    {
        lock (Gate)
        {
            if (series.YearReset)
            {
                if (year < series.LastYear) return;
                if (year > series.LastYear) { series.LastYear = year; series.Counter = 0; }
            }
            if (seq > series.Counter) series.Counter = seq;
            if (!Issued.TryGetValue(series.Id, out var last) || last.Year != (int)series.LastYear || last.Counter < series.Counter)
                Issued[series.Id] = ((int)series.LastYear, series.Counter);
        }
    }

    public static int EnsureDefaults(AppDatabase db, Tenant tenant, string prefix)
    {
        if (tenant == null || Find(db, tenant, Deal) != null) return 0;
        db.NumberSeriesSet.Add(new NumberSeries
        {
            Tenant = tenant,
            DocType = Deal,
            Prefix = string.IsNullOrWhiteSpace(prefix) ? tenant.Code.Substring(0, Math.Min(3, tenant.Code.Length)) : prefix.Trim(),
            Pattern = "{prefix}{yy}{seq:4}",
            Counter = 0,
            YearReset = true,
            LastYear = DateTime.Today.Year,
        });
        return 1;
    }
}
