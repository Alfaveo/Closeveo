namespace Closeveo;

using System;
using System.Linq;

public static class MenuBadges
{

    internal static IQueryable<Guid> DealsWithDraft(AppDatabase db)
        => db.GeneratedDocumentSet.Where(g => g.Deal != null && g.DocumentStatus == DocumentStatus.NEW).Select(g => g.Deal.Id);

    public static string Activities(AppDatabase db, IBusinessContext ctx)
    {
        try
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var count = VisibilityScope.MyActivities(db, ctx)
              .Where(a => a.ActivityState == ActivityState.NEW && a.PlannedTo != null && a.PlannedTo < tomorrow)
              .Where(a => a.Deal == null || !a.Deal.Paused || (a.Deal.PausedUntil != null && a.Deal.PausedUntil <= today))
              .Count();
            return Format(count);
        }
        catch (Exception) { return null; }
    }

    public static string Inquiries(AppDatabase db, IBusinessContext ctx)
    {
        try
        {
            var drafts = DealsWithDraft(db);
            var count = VisibilityScope.MyDeals(db, ctx)
              .Where(d => d.DealStage == DealStage._0NONE
                       && !d.Activities.Any(a => (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                            && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM))
                       && !drafts.Contains(d.Id))
              .Count();
            return Format(count);
        }
        catch (Exception) { return null; }
    }

    public static string Deals(AppDatabase db, IBusinessContext ctx)
    {
        try
        {
            var today = DateTime.Today;
            var drafts = DealsWithDraft(db);
            var count = VisibilityScope.MyDeals(db, ctx)
              .Where(d => (d.DealStage != DealStage._0NONE && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._7WON && d.DealStage != DealStage._8MERGED
                           && !d.Paused
                           && !d.Activities.Any(a => (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                                && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM))
                           && !drafts.Contains(d.Id))
                       || (d.Paused && d.DealStage != DealStage._8MERGED && d.PausedUntil != null && d.PausedUntil <= today))
              .Count();
            return Format(count);
        }
        catch (Exception) { return null; }
    }

    private static string Format(int count) => count == 0 ? null : count.ToString();
}
