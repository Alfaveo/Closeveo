namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

public static class ReportCharts
{

    public static readonly string[] Palette =
    {
        "var(--jv-surface-primary-primaryText,#131b1f)", "#e9a23b", "var(--jv-color-success-tintText,#1e6b4f)", "#6b8a99", "#c9b27c",
        "#3f8f8a", "#8c7aa3", "#b5835a", "#9aa7ac", "#4f6d7a",
    };

    public const int MaxBars = 10;

    private static readonly CultureInfo Cs = CultureInfo.GetCultureInfo("en-US");

    private static string E(string s) => WebUtility.HtmlEncode(s ?? "");

    public static string Number(decimal v) => Math.Round(v).ToString("N0", Cs);

    public static string Percent(decimal v) => Math.Round(v).ToString("0", CultureInfo.InvariantCulture) + " %";

    public static decimal Width(decimal value, decimal max) => max <= 0m || value <= 0m ? 0m : Math.Min(100m, Math.Round(value / max * 100m, 1));

    public static string W(decimal percent)
    {
        var n = percent <= 0m ? 0 : (int)Math.Max(1m, Math.Min(100m, Math.Round(percent, MidpointRounding.AwayFromZero)));
        return "rc-w" + n.ToString(CultureInfo.InvariantCulture);
    }

    public static string Grid(params string[] cards) => Grid((IEnumerable<string>)cards);

    public static string Grid(IEnumerable<string> cards)
        => "<div class=\"rc\">" + string.Concat((cards ?? Enumerable.Empty<string>()).Where(c => !string.IsNullOrEmpty(c))) + "</div>";

    public static string Card(string title, string body)
        => $"<section class=\"rc-card\"><h3 class=\"rc-title\">{E(title)}</h3>{body}</section>";

    public static string Empty() => $"<p class=\"rc-empty\">{E(App.Translations.Reports.NoData)}</p>";

    public static string Bars(IList<(string Name, decimal Value)> rows, Func<decimal, string> format = null, int max = MaxBars)
    {
        var shown = (rows ?? new List<(string, decimal)>()).Take(max > 0 ? max : int.MaxValue).ToList();
        if (shown.Count == 0 || shown.All(r => r.Value == 0m)) return Empty();
        var top = shown.Max(r => r.Value);
        var f = format ?? Number;
        var sb = new StringBuilder("<div class=\"rc-bars\">");
        foreach (var r in shown)
            sb.Append($"<div class=\"rc-bar\"><span class=\"rc-name\">{E(r.Name)}</span><span class=\"rc-track\"><span class=\"rc-c0 {W(Width(r.Value, top))}\"></span></span><span class=\"rc-val\">{E(f(r.Value))}</span></div>");
        return sb.Append("</div>").ToString();
    }

    public static string Months(IList<(string Name, decimal Value)> rows, Func<decimal, string> format = null)
        => (rows ?? new List<(string, decimal)>()).All(r => r.Value == 0m) ? Empty() : Bars(rows, format, 0).Replace("<div class=\"rc-bars\">", "<div class=\"rc-bars rc-months\">");

    public static string Stacked(IList<(string Name, decimal Value)> slices, Func<decimal, string> format = null)
    {
        var parts = (slices ?? new List<(string, decimal)>()).Where(s => s.Value > 0m).ToList();
        var total = parts.Sum(s => s.Value);
        if (parts.Count == 0 || total <= 0m) return Empty();
        var f = format ?? Number;
        var bar = new StringBuilder("<div class=\"rc-stack\">");
        var legend = new StringBuilder("<ul class=\"rc-legend\">");
        for (var i = 0; i < parts.Count; i++)
        {
            var color = "rc-c" + (i % Palette.Length);
            var share = parts[i].Value / total * 100m;
            bar.Append($"<span title=\"{E(parts[i].Name)}: {E(f(parts[i].Value))}\" class=\"{color} {W(share)}\"></span>");
            legend.Append($"<li><span class=\"rc-dot {color}\"></span><span class=\"rc-lname\">{E(parts[i].Name)}</span><span class=\"rc-lval\">{E(f(parts[i].Value))} · {Percent(share)}</span></li>");
        }
        return bar.Append("</div>").ToString() + legend.Append("</ul>");
    }

    public static string Pairs(IList<(string Name, decimal A, decimal B)> rows, string aLabel, string bLabel,
        Func<decimal, string> formatA = null, Func<decimal, string> formatB = null, bool ownScale = false, int max = 0)
    {
        var shown = (rows ?? new List<(string, decimal, decimal)>()).Take(max > 0 ? max : int.MaxValue).ToList();
        if (shown.Count == 0 || shown.All(r => r.A == 0m && r.B == 0m)) return Empty();
        var fa = formatA ?? Number;
        var fb = formatB ?? fa;
        var topA = shown.Max(r => r.A);
        var topB = shown.Max(r => r.B);
        if (!ownScale) topA = topB = Math.Max(topA, topB);
        var sb = new StringBuilder("<ul class=\"rc-legend rc-pairlegend\">");
        sb.Append($"<li><span class=\"rc-dot rc-c0\"></span><span class=\"rc-lname\">{E(aLabel)}</span></li>");
        sb.Append($"<li><span class=\"rc-dot rc-c1\"></span><span class=\"rc-lname\">{E(bLabel)}</span></li></ul>");
        sb.Append("<div class=\"rc-bars rc-pairs\">");
        foreach (var r in shown)
        {
            sb.Append($"<div class=\"rc-pair\"><span class=\"rc-name\">{E(r.Name)}</span><span class=\"rc-two\">");
            sb.Append($"<span class=\"rc-line\"><span class=\"rc-track\"><span class=\"rc-c0 {W(Width(r.A, topA))}\"></span></span><span class=\"rc-val\">{E(fa(r.A))}</span></span>");
            sb.Append($"<span class=\"rc-line\"><span class=\"rc-track\"><span class=\"rc-c1 {W(Width(r.B, topB))}\"></span></span><span class=\"rc-val\">{E(fb(r.B))}</span></span>");
            sb.Append("</span></div>");
        }
        return sb.Append("</div>").ToString();
    }

    public static string Table(IEnumerable<string> headers, IEnumerable<IEnumerable<string>> rows, IEnumerable<string> total)
    {
        static string Row(IEnumerable<string> cells, string css = "")
            => "<tr" + css + ">" + string.Concat(cells.Select(c => $"<td>{E(c)}</td>")) + "</tr>";
        return "<div class=\"rc-scroll\"><table class=\"rc-table\"><thead><tr>"
            + string.Concat(headers.Select(h => $"<th>{E(h)}</th>")) + "</tr></thead><tbody>"
            + string.Concat(rows.Select(r => Row(r))) + Row(total, " class=\"rc-total\"") + "</tbody></table></div>";
    }

    public static List<DateTime> MonthsOf(DateTime from, DateTime to)
    {
        var list = new List<DateTime>();
        if (to < from) return list;
        for (var m = new DateTime(from.Year, from.Month, 1); m <= to; m = m.AddMonths(1))
            list.Add(m);
        return list;
    }

    public static string MonthLabel(DateTime month) => month.ToString("MM/yy", CultureInfo.InvariantCulture);

    public static List<(string Name, decimal Value)> ByMonth<T>(IEnumerable<T> items, Func<T, DateTime> date, Func<T, decimal> value, DateTime from, DateTime to)
    {
        var sums = (items ?? Enumerable.Empty<T>()).GroupBy(x => MonthKey(date(x))).ToDictionary(g => g.Key, g => g.Sum(value));
        return MonthsOf(from, to).Select(m => (MonthLabel(m), sums.TryGetValue(MonthKey(m), out var v) ? v : 0m)).ToList();
    }

    public static int MonthKey(DateTime d) => d.Year * 100 + d.Month;

    public static string Css() => ThemeCss.Apply(@"
" + string.Concat(Palette.Select((c, i) => ".rc-c" + i + "{background:" + c + "}\n"))
        + string.Concat(Enumerable.Range(0, 101).Select(n => ".rc-w" + n + "{width:" + n + "%}\n")) + @"
.rc{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:28px 40px;margin-top:24px}
.rc-card{min-width:0;padding-top:12px;border-top:1px solid #dfe5e3}
.rc-title{margin:0 0 12px;font-size:16px;font-weight:600;color:#131b1f}
.rc-empty{margin:0;color:var(--jv-surface-primary-secondaryText,#55626a);font-size:13px}
.rc-bars{display:flex;flex-direction:column;gap:8px}
.rc-months{gap:4px}
.rc-months .rc-bar{grid-template-columns:48px 1fr auto}
.rc-bar{display:grid;grid-template-columns:minmax(90px,35%) 1fr auto;align-items:center;gap:10px;font-size:13px}
.rc-name{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:#131b1f}
.rc-track{display:block;background:#f2f5f4;border-radius:4px;height:14px;overflow:hidden;flex:1 1 auto;min-width:0}
.rc-track span{display:block;height:100%;border-radius:4px}
.rc-val{font-variant-numeric:tabular-nums;color:#131b1f;font-weight:600;white-space:nowrap}
.rc-pair{display:grid;grid-template-columns:minmax(90px,35%) 1fr;align-items:center;gap:10px;font-size:13px}
.rc-two{display:flex;flex-direction:column;gap:3px;min-width:0}
.rc-line{display:flex;align-items:center;gap:10px}
.rc-line .rc-track{height:10px}
.rc-stack{display:flex;height:16px;border-radius:4px;overflow:hidden;background:#f2f5f4;margin-bottom:12px}
.rc-stack span{display:block;height:100%;flex:0 1 auto}
.rc-stack span:last-child{flex:1 1 auto}
.rc-legend{list-style:none;margin:0;padding:0;display:flex;flex-direction:column;gap:6px;font-size:13px;min-width:0}
.rc-legend li{display:flex;align-items:center;gap:8px}
.rc-pairlegend{flex-direction:row;gap:16px;margin-bottom:10px}
.rc-dot{width:10px;height:10px;border-radius:3px;flex:0 0 10px}
.rc-lname{color:#131b1f;flex:1 1 auto;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.rc-pairlegend .rc-lname{flex:0 1 auto}
.rc-scroll{overflow-x:auto}
.rc-table{width:100%;border-collapse:collapse;font-size:14px;color:#131b1f}
.rc-table th,.rc-table td{padding:8px 10px;border-bottom:1px solid #dfe5e3;text-align:right;white-space:nowrap;font-variant-numeric:tabular-nums}
.rc-table th{font-size:13px;font-weight:600;color:var(--jv-surface-primary-secondaryText,#55626a)}
.rc-table th:first-child,.rc-table td:first-child{text-align:left;white-space:normal}
.rc-table .rc-total td{font-weight:600;border-bottom:0}
.rc-lval{color:var(--jv-surface-primary-secondaryText,#55626a);font-variant-numeric:tabular-nums;white-space:nowrap}
");
}
