namespace Closeveo;

using System.Linq;

public static class VisibilityScope
{
    public static bool CanSeeAllActivities(AppDatabase db, IBusinessContext ctx) => Scope.CanSeeAllActivities(db, ctx);

    public static bool CanSeeAllDeals(AppDatabase db, IBusinessContext ctx) => Scope.CanSeeAllDeals(db, ctx);

    public readonly struct Preferences
    {
        public readonly bool ShowSystem;
        public readonly bool ShowCancelled;
        public Preferences(bool showSystem, bool showCancelled) { ShowSystem = showSystem; ShowCancelled = showCancelled; }
    }

    public static Preferences PreferencesOf(AppDatabase db, IBusinessContext ctx)
    {
        var me = UserUtils.CurrentAppUser(db, ctx?.User);
        return new Preferences(me != null && me.ShowSystemActivities, me != null && me.ShowCancelledActivities);
    }

    public static bool CanSeeSystemSteps(AppDatabase db, IBusinessContext ctx) => Scope.CanSeeSystemSteps(db, ctx);

    public static IQueryable<Activity> Apply(IQueryable<Activity> activities, Preferences preferences)
    {
        if (!preferences.ShowSystem) activities = WithoutSystemSteps(activities);
        if (!preferences.ShowCancelled) activities = WithoutCancelled(activities);
        return activities;
    }

    public static IQueryable<Activity> Activities(IQueryable<Activity> all, AppDatabase db, IBusinessContext ctx)
      => Scope.Activities(all, db, ctx);

    public static IQueryable<Activity> MyActivities(IQueryable<Activity> all, AppDatabase db, IBusinessContext ctx)
      => Scope.MyActivities(all, db, ctx);

    public static IQueryable<Activity> MyActivities(AppDatabase db, IBusinessContext ctx)
    {
        var mine = Scope.MineOfTenant(db.ActivitySet, db, ctx);
        return CanSeeSystemSteps(db, ctx) ? mine : WithoutSystemSteps(mine);
    }

    public static IQueryable<Deal> MyDeals(AppDatabase db, IBusinessContext ctx)
      => Scope.MyDeals(db.DealSet, db, ctx);

    public static IQueryable<Activity> VisibleFor(AppDatabase db, IBusinessContext ctx, IQueryable<Activity> activities)
      => Apply(activities, PreferencesOf(db, ctx));

    internal static IQueryable<Activity> WithoutSystemSteps(IQueryable<Activity> activities)
      => Scope.WithoutSystemSteps(activities);

    internal static IQueryable<Activity> WithoutCancelled(IQueryable<Activity> activities)
      => activities.Where(a => a.ActivityState == null || a.ActivityState != ActivityState.CANCEL);

    public static IQueryable<Deal> Deals(IQueryable<Deal> all, AppDatabase db, IBusinessContext ctx)
      => Scope.Deals(all, db, ctx);

    public static IQueryable<GeneratedDocument> Documents(IQueryable<GeneratedDocument> all, AppDatabase db, IBusinessContext ctx)
      => Scope.Documents(all, db, ctx);

    public static IQueryable<Deal> KanbanDeals(IQueryable<Deal> all, AppDatabase db, IBusinessContext ctx)
      => Scope.KanbanDeals(all, db, ctx);
}
