namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public static class WorkQueueHtmlUtils
{

    public static string Figures(WorkQueueUtils.QueueModel m) => "<div class=\"wq wq-top wq-first\">" + Summary(m) + "</div>";

    public static string Today(WorkQueueUtils.QueueModel m) => "<div class=\"wq wq-top\">" + TodayCard(m) + "</div>";

    public static string Render(WorkQueueUtils.QueueModel m)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"wq\">");

        var waiting = m.Of(WorkQueueUtils.Section.Waiting).ToArray();
        var urgentDrafts = m.Items.Where(i => i.UrgentDraft24h && i.Section != WorkQueueUtils.Section.Waiting).ToArray();
        sb.Append(UnsentDraftsCard(urgentDrafts, m.ComputedAt));
        sb.Append(InvitationsCard(m));
        sb.Append(FailedCard(waiting.Where(i => i.Stuck).ToArray()));
        sb.Append(OverdueCard(m));
        sb.Append(Card("nodate", App.Translations.MyDay.SecNoDate, App.Translations.MyDay.HintNoDate,
          m.Of(WorkQueueUtils.Section.NoDateOrNoStep).ToArray(), (b, items) => { foreach (var i in items) b.Append(Row(i, false)); }));
        sb.Append(OutlookCard(m));
        sb.Append(Card("waiting", App.Translations.MyDay.SecWaiting, App.Translations.MyDay.HintWaiting,
          waiting.Where(i => !i.Stuck).ToArray(), (b, items) => { foreach (var i in items) b.Append(Row(i, false)); }));

        sb.Append("</div>");
        return sb.ToString();
    }

    public static string Title(Tenant tenant)
        => App.Translations.MyDay.Title + (string.IsNullOrWhiteSpace(tenant?.Name) ? "" : " – " + tenant.Name);

    public static string Subtitle(DateTime now)
    {
        var day = now.ToString("dddd d. M. yyyy", Culture);
        return day.Length > 0 ? char.ToUpper(day[0], Culture) + day.Substring(1) : day;
    }

    public static WorkQueueUtils.QueueModel Cached(AppDatabase db, IBusinessContext ctx)
    {
        var key = ctx?.User?.Id.ToString() ?? "";
        if (Memo.TryGetValue(key, out var e) && DateTime.UtcNow - e.At < TimeSpan.FromSeconds(5)) return e.Model;
        var model = WorkQueueUtils.Compute(db, ctx);
        Memo[key] = (DateTime.UtcNow, model);
        if (Memo.Count > 500) Memo.Clear();
        return model;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, WorkQueueUtils.QueueModel Model)> Memo = new();

    public static string Css() => ThemeCss.Apply(CssRaw);

    private const string CssRaw = """
.wq{color:#131b1f;font-size:14px;line-height:20px;container-type:inline-size;margin-top:-16px}
.wq-top{margin-top:0}
.wq-first{margin-top:12px}
.wq-top .wq-sum,.wq-top .wq-sec{margin-bottom:0}
.wq a{color:inherit;text-decoration:none}
.wq-sum{display:grid;grid-auto-flow:column;grid-auto-columns:minmax(0,1fr);border:1px solid #dfe5e3;border-radius:10px;background:#fff;padding:12px 0;margin:0 0 12px}
.wq-fig{display:flex;flex-direction:column;min-width:0;padding:0 24px;border-left:1px solid #ebefee}
.wq-fig:first-child{border-left:0;padding-left:16px}
.wq-fig-top{display:flex;align-items:baseline;gap:6px;white-space:nowrap}
.wq-fig-num{font-size:28px;line-height:32px;font-weight:600;font-variant-numeric:tabular-nums}
.wq-fig-lbl{font-size:14px;line-height:20px}
.wq-fig-sub{font-size:12px;line-height:16px;color:#55626a;margin-top:2px}
.wq-fig.bad .wq-fig-num,.wq-fig.bad .wq-fig-lbl{color:#7a1f17}
.wq-fig.good .wq-fig-num{color:#1e6b4f}
.wq-fig.ok .wq-fig-num,.wq-fig.ok .wq-fig-sub{color:#1e6b4f}
.wq-fig.zero .wq-fig-num{color:#8d999e;font-weight:500}
.wq-sec{border:1px solid #dfe5e3;border-radius:10px;margin:0 0 12px;background:#fff;overflow:hidden}
.wq-sec.overdue,.wq-sec.failed{background:var(--jv-color-danger-lightest,#f9d5ce);border-color:var(--jv-color-danger-lightest,#f9d5ce)}
.wq-sec.overdue a.wq-row:hover,.wq-sec.failed a.wq-row:hover{background:rgba(122,31,23,.08)}
.wq-sec.invite{background:rgba(233,162,59,.1);border-color:#e9a23b}
.wq-sec.invite a.wq-row:hover{background:rgba(233,162,59,.14)}
.wq-head{padding:12px 16px 4px}
.wq-head-line{display:flex;align-items:center;gap:8px}
.wq-sec-title{font-size:16px;line-height:24px;font-weight:600;letter-spacing:-.01em}
.wq-count{font-size:12px;line-height:18px;font-weight:600;color:#55626a;background:#eef2f1;border-radius:10px;padding:0 6px;font-variant-numeric:tabular-nums}
.wq-hint{color:#55626a;font-size:12px;line-height:16px;margin-top:2px}
.wq-day{padding:16px 16px 4px;color:#55626a;font-size:12px;line-height:16px;font-weight:600;text-transform:uppercase;letter-spacing:.04em}
.wq-day-hint{display:block;font-size:12px;font-weight:400;margin-top:2px;text-transform:none;letter-spacing:0}
.wq-head+.wq-day{padding-top:4px}
.wq a.wq-row{display:grid;grid-template-columns:112px minmax(0,1fr) auto 12px;grid-template-areas:"when main act chev";align-items:start;column-gap:12px;padding:12px 16px;border-top:1px solid #ebefee;min-height:44px;box-sizing:border-box}
.wq .wq-head+a.wq-row,.wq .wq-day+a.wq-row{border-top:0}
.wq-item{display:flex;align-items:stretch;border-top:1px solid #ebefee}
.wq .wq-head+.wq-item,.wq .wq-day+.wq-item{border-top:0}
.wq .wq-item>a.wq-row{flex:1 1 auto;min-width:0;padding-left:8px;border-top:0}
.wq .wq-star{flex:0 0 auto;box-sizing:content-box;width:20px;padding:12px 0 12px 12px;text-align:center;font-size:16px;line-height:20px;color:#b2bdb9;text-decoration:none}
.wq .wq-star:hover{color:#e9a23b}
.wq .wq-item.important .wq-star{color:#e9a23b}
.wq-item.important .wq-title{font-weight:700}
.wq-divider{height:0;border-top:2px solid #dfe5e3;margin:0 16px}
.wq .wq-day+a.wq-row{padding-top:8px}
.wq a.wq-row:hover{background:#f5f7f6}
.wq a.wq-row:focus-visible{outline:2px solid #e9a23b;outline-offset:-2px}
.wq-when{grid-area:when;color:#131b1f;font-size:13px;font-weight:600;font-variant-numeric:tabular-nums;white-space:nowrap}
.wq-date{letter-spacing:normal}
.wq-ago{display:block;font-size:12px;line-height:16px;font-weight:400}
.wq-state{display:inline-block;font-size:12px;line-height:16px;font-weight:500;border-radius:10px;padding:0 6px;background:#eef2f1;color:#55626a}
.wq-state.warn{background:#fde8bf;color:#8a4b08}
.wq a.wq-row.late .wq-when{color:#7a1f17;font-weight:600}
.wq a.wq-row.passed .wq-when{color:#55626a}
.wq-main{grid-area:main;min-width:0;display:flex;flex-direction:column}
.wq-title{font-weight:600;overflow-wrap:anywhere}
.wq-co{font-weight:400;color:#55626a}
.wq a.wq-row:hover .wq-title{text-decoration:underline}
.wq-meta{color:#55626a;font-size:12px;line-height:16px;margin-top:2px;overflow-wrap:anywhere}
.wq-kind{font-weight:500;color:#55626a}
.wq-act{grid-area:act;align-self:start;justify-self:end;font-size:13px;font-weight:600;white-space:nowrap;color:#131b1f}
.wq-act::after{content:' ›';color:#7a868b}

.wq a.wq-row:hover .wq-act{text-decoration:underline;text-underline-offset:3px}
.wq a.wq-row:hover .wq-act::after{color:#131b1f}
.wq-short{display:none}
.wq-chev{grid-area:chev;color:#7a868b;font-size:16px;line-height:20px;text-align:right}
.wq a.wq-row:hover .wq-chev{color:#131b1f}
.wq-sec.waiting .wq-title{font-weight:400;color:#55626a}
.wq-empty{display:flex;flex-wrap:wrap;align-items:baseline;gap:4px 8px;padding:0 16px 12px;color:#55626a}
.wq a.wq-next{color:#131b1f;font-weight:500;text-decoration:underline;text-decoration-color:#e9a23b;text-underline-offset:3px}
@container (max-width:600px){
.wq-sum{padding:8px 0;align-items:start}
.wq-long{display:none}
.wq-short{display:inline}
.wq-fig-top{flex-direction:column;align-items:flex-start;gap:0;white-space:normal}
.wq-fig-lbl{font-size:12px;line-height:16px}
.wq-fig,.wq-fig:first-child{padding:0 12px;border-left:0}
.wq-fig-num{font-size:22px;line-height:28px}
.wq-fig-sub{display:none}
.wq a.wq-row{grid-template-columns:minmax(0,1fr) auto;grid-template-areas:"when chev" "main main" "act act";row-gap:2px;padding:10px 12px}
.wq-when{font-size:13px;line-height:20px}
.wq-when.empty{display:none}
.wq-act{margin-top:4px;justify-self:start}
.wq-ago{display:inline;margin-left:6px}
.wq-head{padding:10px 12px 4px}
.wq-day{padding:16px 12px 4px}
.wq-empty{padding:0 12px 10px}
}
""";

    private static string Summary(WorkQueueUtils.QueueModel m)
    {
        var sb = new StringBuilder("<div class=\"wq-sum\">");

        var overdue = m.CountOf(WorkQueueUtils.Section.OverdueThisWeek) + m.CountOf(WorkQueueUtils.Section.OverdueBacklog);
        if (overdue > 0)
            sb.Append(Figure(overdue, App.Translations.MyDay.FigOverdue, null, "bad"));

        string doneSub;
        if (m.DoneToday <= 0) doneSub = App.Translations.MyDay.NothingYet;
        else
        {
            var talks = Math.Min(m.ConversationsDone, m.DoneToday);
            doneSub = string.Join(" · ", new[]
            {
                Plural(talks, App.Translations.MyDay.CallsOne, App.Translations.MyDay.CallsFew, App.Translations.MyDay.CallsMany),
                talks > 0 ? Plural(m.DoneToday - talks, App.Translations.MyDay.OtherStepsOne, App.Translations.MyDay.OtherStepsFew, App.Translations.MyDay.OtherStepsMany) : null,
            }.Where(p => p != null));
            if (doneSub.Length == 0) doneSub = null;
        }
        sb.Append(Figure(m.DoneToday, App.Translations.MyDay.FigDone, doneSub, m.DoneToday > 0 ? "good" : "zero"));

        sb.Append(Figure(m.StreakDays,
          PluralWord(m.StreakDays, App.Translations.MyDay.StreakOne, App.Translations.MyDay.StreakFew, App.Translations.MyDay.StreakMany),
          Motivation(m), m.StreakDays > 0 ? "" : "zero",
          PluralWord(m.StreakDays, App.Translations.MyDay.StreakShortOne, App.Translations.MyDay.StreakShortFew, App.Translations.MyDay.StreakShortMany)));

        sb.Append("</div>");
        return sb.ToString();
    }

    private static string Figure(int value, string label, string sub, string cls, string shortLabel = null)
    {
        var subHtml = string.IsNullOrEmpty(sub) ? "" : $"<span class=\"wq-fig-sub\">{E(sub)}</span>";
        var lbl = shortLabel == null
          ? $"<span class=\"wq-fig-lbl\">{E(label)}</span>"
          : $"<span class=\"wq-fig-lbl wq-long\">{E(label)}</span><span class=\"wq-fig-lbl wq-short\">{E(shortLabel)}</span>";
        return $"<div class=\"wq-fig {cls}\"><span class=\"wq-fig-top\"><span class=\"wq-fig-num\">{value}</span>"
             + $"{lbl}</span>{subHtml}</div>";
    }

    private static string Motivation(WorkQueueUtils.QueueModel m)
    {
        if (m.StreakDays <= 0)
            return m.BestStreakDays > 0 ? App.Translations.MyDay.StreakZero : null;
        if (m.StreakDays < 3) return App.Translations.MyDay.StreakStart;
        if (m.StreakDays >= m.BestStreakDays) return App.Translations.MyDay.StreakRecord;
        return Texts.Format(App.Translations.MyDay.StreakToGo,
          Plural(m.BestStreakDays - m.StreakDays, App.Translations.MyDay.DaysOne, App.Translations.MyDay.DaysFew, App.Translations.MyDay.DaysMany),
          Plural(m.BestStreakDays, App.Translations.MyDay.DaysOne, App.Translations.MyDay.DaysFew, App.Translations.MyDay.DaysMany));
    }

    private static string Plural(int count, string one, string few, string many)
      => count <= 0 ? null : $"{count} {PluralWord(count, one, few, many)}";

    private static string PluralWord(int count, string one, string few, string many)
      => count == 1 ? one : count >= 2 && count <= 4 ? few : many;

    private static string Card(string cls, string title, string hint, WorkQueueUtils.QueueItem[] items,
      Action<StringBuilder, WorkQueueUtils.QueueItem[]> body)
    {
        if (items.Length == 0) return "";
        var sb = new StringBuilder(Head(cls, title, items.Length, hint));
        body(sb, items);
        sb.Append("</section>");
        return sb.ToString();
    }

    private static string Head(string cls, string title, int count, string hint)
    {
        var sb = new StringBuilder($"<section class=\"wq-sec {cls}\">");
        sb.Append("<div class=\"wq-head\"><div class=\"wq-head-line\">");
        sb.Append($"<span class=\"wq-sec-title\">{E(title)}</span>");
        if (count > 0) sb.Append($"<span class=\"wq-count\">{count}</span>");
        sb.Append("</div>");
        if (!string.IsNullOrWhiteSpace(hint)) sb.Append($"<div class=\"wq-hint\">{E(hint)}</div>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string SubHead(string label, string hint = null)
      => $"<div class=\"wq-day\">{E(label)}{(string.IsNullOrWhiteSpace(hint) ? "" : $"<span class=\"wq-day-hint\">{E(hint)}</span>")}</div>";

    private static string UnsentDraftsCard(WorkQueueUtils.QueueItem[] items, DateTime now)
      => Card("failed", "Not sent to customer (> 24 h)", "Email drafts waiting for more than 24 hours.", items, (b, rows) =>
      {
          foreach (var i in rows)
              b.Append(Row(i, i.PlannedTo.HasValue, primary: true, now: now));
      });

    private static string InvitationsCard(WorkQueueUtils.QueueModel m)
      => Card("invite", App.Translations.MyDay.SecInvitations, App.Translations.MyDay.HintInvitations,
        m.Items.Where(i => i.InvitationToSend && i.Section != WorkQueueUtils.Section.Today).ToArray(), (b, rows) =>
      {
          foreach (var i in rows)
              b.Append(Row(i, true));
      });

    private static string FailedCard(WorkQueueUtils.QueueItem[] items)
      => Card("failed", App.Translations.MyDay.SecFailed, null, items, (b, rows) =>
      {
          foreach (var i in rows)
              b.Append(Row(i, i.PlannedTo.HasValue, failed: true));
      });

    private static string OverdueCard(WorkQueueUtils.QueueModel m)
    {
        var week = m.Of(WorkQueueUtils.Section.OverdueThisWeek).Where(i => !i.UrgentDraft24h).ToArray();
        var older = m.Of(WorkQueueUtils.Section.OverdueBacklog).Where(i => !i.UrgentDraft24h).ToArray();

        var both = week.Length > 0 && older.Length > 0;
        return Card("overdue", App.Translations.MyDay.TileOverdue, null, week.Concat(older).ToArray(), (b, _) =>
        {
            if (week.Length > 0)
            {
                if (both) b.Append(SubHead(App.Translations.MyDay.SubThisWeek));
                foreach (var i in week) b.Append(Row(i, true, now: m.ComputedAt));
            }
            if (older.Length > 0)
            {
                if (both) b.Append(SubHead(App.Translations.MyDay.SubOlder));
                foreach (var i in older) b.Append(Row(i, true, now: m.ComputedAt));
            }
        });
    }

    private static string TodayCard(WorkQueueUtils.QueueModel m)
    {
        var today = m.Of(WorkQueueUtils.Section.Today).ToArray();
        if (today.Length > 0)
            return Card("today", App.Translations.MyDay.SecToday, null, today, (b, rows) =>
            {
                var first = rows.FirstOrDefault(i => ActionOf(i, false) != null);
                RowsWithDivider(b, rows, i => Row(i, false, primary: i == first));
            });

        var sb = new StringBuilder(Head("today", App.Translations.MyDay.SecToday, 0, null));
        sb.Append("<div class=\"wq-empty\">");
        if (!m.Items.Any())
        {
            sb.Append($"<span>{E(App.Translations.MyDay.NothingOpen)}</span>");
        }
        else
        {
            sb.Append($"<span>{E(App.Translations.MyDay.TodayEmpty)}</span>");
            var noStep = m.CountOf(WorkQueueUtils.Section.NoDateOrNoStep);
            var next = m.Of(WorkQueueUtils.Section.Tomorrow).Concat(m.Of(WorkQueueUtils.Section.Later))
              .FirstOrDefault(i => i.PlannedTo.HasValue);
            if (noStep > 0)
                sb.Append($"<span>{E(Texts.Format(noStep == 1 ? App.Translations.MyDay.UseTimeOne
                  : noStep <= 4 ? App.Translations.MyDay.UseTimeFew : App.Translations.MyDay.UseTimeMany, noStep))}</span>");
            else if (next != null)
            {
                var when = next.Section == WorkQueueUtils.Section.Tomorrow
                  ? App.Translations.MyDay.PartTomorrow : DayLabel(next.PlannedTo.Value);
                var label = Texts.Format(App.Translations.MyDay.TodayNext, $"{when} {TimeCell(next)}".Trim());
                var t = next.Title ?? "";
                var dot = t.LastIndexOf(" · ", StringComparison.Ordinal);
                if (dot > 0) t = t.Substring(0, dot);
                if (t.Length > 40) t = t.Substring(0, 39).TrimEnd() + "…";
                sb.Append($"<a class=\"wq-next\" href=\"{next.Url}\">{E(label)} – {E(t)}</a>");
            }
        }
        sb.Append("</div></section>");
        return sb.ToString();
    }

    private static string OutlookCard(WorkQueueUtils.QueueModel m)
    {
        var tomorrow = m.Of(WorkQueueUtils.Section.Tomorrow).Where(i => !i.InvitationToSend).ToArray();
        var later = m.Of(WorkQueueUtils.Section.Later).Where(i => !i.InvitationToSend).ToArray();
        var both = tomorrow.Length > 0 && later.Length > 0;
        return Card("outlook", App.Translations.MyDay.SecOutlook, null, tomorrow.Concat(later).ToArray(), (b, _) =>
        {
            if (tomorrow.Length > 0)
            {
                if (both) b.Append(SubHead(App.Translations.MyDay.SecTomorrow));
                RowsWithDivider(b, tomorrow, i => Row(i, false));
            }
            if (later.Length > 0)
            {
                if (both) b.Append(SubHead(App.Translations.MyDay.SecLater));
                RowsWithDivider(b, later, i => Row(i, i.PlannedTo.HasValue));
            }
        });
    }

    private static bool NeedsResult(WorkQueueUtils.QueueItem item)
      => item.Overdue && item.Section == WorkQueueUtils.Section.Today
         && (item.Kind == "Call" || item.Kind == "Meeting") && string.IsNullOrWhiteSpace(item.ActionLabel);

    private static string ActionOf(WorkQueueUtils.QueueItem item, bool failed)
      => failed ? App.Translations.MyDay.FailedAction
       : !string.IsNullOrWhiteSpace(item.ActionLabel) ? item.ActionLabel
       : item.Section == WorkQueueUtils.Section.NoDateOrNoStep ? App.Translations.MyDay.PlanStep
       : null;

    private static string Ago(DateTime planned, DateTime now)
    {
        var days = (now.Date - planned.Date).Days;
        if (days <= 0) return null;
        return days == 1 ? App.Translations.MyDay.Yesterday : Texts.Format(App.Translations.MyDay.DaysAgo, days);
    }

    private static string Row(WorkQueueUtils.QueueItem item, bool showDate, bool failed = false, bool primary = false, DateTime? now = null)
    {
        var passed = item.Overdue && item.Section == WorkQueueUtils.Section.Today;
        var state = !item.Overdue || failed ? "" : passed ? " passed" : " late";
        var sb = new StringBuilder($"<a class=\"wq-row{state}\" href=\"{item.Url}\">");
        sb.Append($"<span class=\"wq-when{(item.PlannedTo.HasValue ? "" : " empty")}\">");
        if (!item.PlannedTo.HasValue)
        {

        }
        else
        {
            if (showDate) sb.Append($"<span class=\"wq-date\">{E(DayLabel(item.PlannedTo.Value))}</span> ");
            sb.Append(E(TimeCell(item)));
            var ago = now.HasValue ? Ago(item.PlannedTo.Value, now.Value) : null;
            if (ago != null) sb.Append($"<span class=\"wq-ago\">{E(ago)}</span>");
        }
        sb.Append("</span>");

        sb.Append("<span class=\"wq-main\">");
        var title = item.Title ?? "";
        var cut = title.LastIndexOf(" · ", StringComparison.Ordinal);
        if (cut > 0)
            sb.Append($"<span class=\"wq-title\">{E(title.Substring(0, cut))}<span class=\"wq-co\"> · {E(title.Substring(cut + 3))}</span></span>");
        else
            sb.Append($"<span class=\"wq-title\">{E(title)}</span>");

        var kind = KindLabel(item.Kind);

        var label = failed ? null
          : passed ? (NeedsResult(item) ? App.Translations.MyDay.PassedNoResult : App.Translations.MyDay.PassedToday)
          : null;
        var reason = failed || string.IsNullOrWhiteSpace(item.Reason) ? null : Shorten(item.Reason);
        var aiState = reason != null && !string.IsNullOrWhiteSpace(item.ActionLabel) ? reason : null;
        if (aiState != null) reason = null;

        var rest = new[] { ContextBeyondTitle(item.Title, item.Context), reason }
          .Where(p => !string.IsNullOrWhiteSpace(p))
          .Where(p => string.IsNullOrEmpty(kind) || !p.StartsWith(kind, StringComparison.OrdinalIgnoreCase))
          .Select(E).ToList();
        var parts = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(kind)) parts.Add($"<span class=\"wq-kind\">{E(kind)}</span>");
        if (label != null) parts.Add($"<span class=\"wq-state warn\">{E(label)}</span>");
        parts.AddRange(rest);
        if (aiState != null) parts.Add($"<span class=\"wq-state{(item.InvitationToSend ? " warn" : "")}\">{E(aiState)}</span>");
        if (parts.Count > 0)
            sb.Append($"<span class=\"wq-meta\">{string.Join(" · ", parts)}</span>");
        sb.Append("</span>");

        var action = ActionOf(item, failed);
        if (action != null)
            sb.Append($"<span class=\"wq-act{(primary ? " primary" : "")}\">{E(action)}</span>");
        else
            sb.Append("<span class=\"wq-chev\">›</span>");
        sb.Append("</a>");

        if (!item.ActivityId.HasValue) return sb.ToString();
        return $"<div class=\"wq-item{(item.Important ? " important" : "")}\"><a class=\"wq-star\" href=\"{E(StarUrl(item.ActivityId.Value))}\" title=\"{E(item.Important ? App.Translations.MyDay.ImportantStar : App.Translations.MyDay.NotImportantStar)}\">{(item.Important ? "★" : "☆")}</a>{sb}</div>";
    }

    private static string StarUrl(Guid activityId)
    {
        string page;
        try { page = App.Urls.Pages.ToggleActivityImportant.Generate(); }
        catch (Exception) { page = "/app/toggle-activity-important"; }
        return page + (page.Contains("?") ? "&" : "?") + "Activity=" + activityId + "&displayAsModal=True";
    }

    private static void RowsWithDivider(StringBuilder b, IEnumerable<WorkQueueUtils.QueueItem> rows, Func<WorkQueueUtils.QueueItem, string> row)
    {
        var list = rows.ToList();
        var important = list.Any(i => i.Important) && list.Any(i => !i.Important);
        DateTime? day = null; var sawImportant = false;
        foreach (var i in list)
        {
            var d = i.PlannedTo?.Date;
            if (d != day) { day = d; sawImportant = false; }
            if (important && sawImportant && !i.Important) { b.Append("<div class=\"wq-divider\"></div>"); sawImportant = false; }
            if (i.Important) sawImportant = true;
            b.Append(row(i));
        }
    }

    private static string ContextBeyondTitle(string title, string context)
    {
        if (string.IsNullOrWhiteSpace(context)) return null;
        var ctx = context.Trim();
        title ??= "";
        if (title.Contains(ctx, StringComparison.OrdinalIgnoreCase)) return null;

        var dash = ctx.LastIndexOf(" – ", StringComparison.Ordinal);
        if (dash > 0)
        {
            var tail = ctx.Substring(dash + 3).Trim();
            if (tail.Length >= 3 && title.Contains(tail, StringComparison.OrdinalIgnoreCase)) return null;
        }
        var cut = title.LastIndexOf(" · ", StringComparison.Ordinal);
        if (cut < 0) return ctx;
        var company = title.Substring(cut + 3).Trim();
        if (company.Length < 3) return ctx;

        var flat = ctx.Replace("(", "").Replace(")", "");
        while (flat.Contains("  ")) flat = flat.Replace("  ", " ");
        if (!flat.Contains(company, StringComparison.OrdinalIgnoreCase)) return ctx;
        var rest = flat.Replace(company, "", StringComparison.OrdinalIgnoreCase);
        while (rest.Contains("  ")) rest = rest.Replace("  ", " ");

        rest = System.Text.RegularExpressions.Regex.Replace(rest, @"\s*[–·,-]\s*(?=[–·,-])", "");
        rest = rest.Trim(' ', '–', '-', '·', ',');
        return rest.Length > 0 ? rest : null;
    }

    private static string DayLabel(DateTime day) => day.ToString("ddd d. M.", Culture).Replace(' ', '\u00a0');

    private static string TimeCell(WorkQueueUtils.QueueItem item)
    {
        if (!item.PlannedTo.HasValue) return "";
        if (item.AllDay) return App.Translations.MyDay.AllDay;
        return item.PlannedTo.Value.ToString("HH:mm", Culture);
    }

    private static string KindLabel(string kind) => kind switch
    {
        "Call" => App.Translations.MyDay.KindCall,
        "Meeting" => App.Translations.MyDay.KindMeeting,
        "Email" => App.Translations.MyDay.KindEmail,
        "Email in" => App.Translations.MyDay.KindEmailIn,
        "Document" => App.Translations.MyDay.KindDocument,
        "Deal" => App.Translations.MyDay.KindDeal,
        "Inquiry" => App.Translations.MyDay.KindInquiry,
        "Activity" => App.Translations.MyDay.KindActivity,
        _ => kind ?? "",
    };

    private static string Shorten(string text)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        while (single.Contains("  ")) single = single.Replace("  ", " ");
        return single.Length <= 120 ? single : single.Substring(0, 117) + "...";
    }

    private static CultureInfo Culture => CultureInfo.CurrentCulture;

    private static string E(string s) => Html.E(s);
}
