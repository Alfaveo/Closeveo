namespace Closeveo;

using System;
using System.Linq;

public static class DealPause
{

    public static string Validate(bool? alreadyPaused, DateTime? until, string reason, DateTime today, bool isInquiry = false, bool isClosed = false, bool isMerged = false)
    {
        if (alreadyPaused == null) return App.Translations.Pause.NoDeal;
        if (isMerged) return App.Translations.Deals.MergedDealLocked;
        if (isClosed) return App.Translations.Pause.CannotPauseClosed;
        if (isInquiry) return App.Translations.Pause.CannotPauseInquiry;
        if (!until.HasValue) return App.Translations.Pause.NeedDate;
        if (until.Value.Date <= today.Date) return App.Translations.Pause.DateInFuture;
        if (string.IsNullOrWhiteSpace(reason)) return App.Translations.Pause.NeedReason;
        return null;
    }

    public static void Pause(Deal deal, DateTime until, string reason)
    {
        deal.Paused = true;
        deal.PausedUntil = until.Date;
        deal.PauseReason = (reason ?? "").Trim();
    }

    public static void Resume(Deal deal)
    {
        deal.Paused = false;
        deal.PausedUntil = null;
    }

    public static bool IsHidden(bool paused, DateTime? until, DateTime today)
        => paused && (!until.HasValue || until.Value.Date > today.Date);

    public static bool IsDue(bool paused, DateTime? until, DateTime today)
        => paused && until.HasValue && until.Value.Date <= today.Date;

    public static string Note(Deal deal)
    {
        if (deal == null || !deal.Paused) return "";
        var date = deal.PausedUntil.HasValue ? deal.PausedUntil.Value.ToShortDateString() : "?";
        var reason = (deal.PauseReason ?? "").Trim();
        return reason == "" ? Texts.Format(App.Translations.Pause.NoteNoReason, date) : Texts.Format(App.Translations.Pause.Note, date, reason);
    }

    public static string Summary(AppDatabase db, IBusinessContext ctx)
    {
        var today = DateTime.Today;
        var paused = PausedDeals(db, ctx).Select(d => d.PausedUntil).ToList();
        return SummaryText(paused.Count, paused.Count(u => IsDue(true, u, today)));
    }

    public static string SummaryText(int paused, int due)
        => due == 0 ? Texts.Format(App.Translations.Pause.SummaryPaused, paused)
                    : Texts.Format(App.Translations.Pause.SummaryPausedDue, paused, due);

    public static IQueryable<Deal> PausedDeals(AppDatabase db, IBusinessContext ctx)
        => Scope.Deals(db.DealSet, db, ctx).Where(d => d.Paused && d.DealStage != DealStage._8MERGED);
}
