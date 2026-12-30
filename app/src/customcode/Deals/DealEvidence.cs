namespace Closeveo;

using System;
using System.Collections.Generic;

public static class DealEvidence
{

    public static Activity[] ActivitiesOf(AppDatabase db, Deal deal,
        bool includeSystemSteps = false, bool onlySuccessful = false)
    {
        var rows = Happened(db.ActivitySet.Where(a => a.Deal == deal))
            .Where(a => !onlySuccessful
                || a.ActivityState == ActivityState.NEXT
                || a.ActivityState == ActivityState.STAY
                || a.ActivityState == ActivityState.CLOSE);

        if (!includeSystemSteps)
            rows = VisibilityScope.WithoutSystemSteps(rows);

        return rows
            .ToArray()
            .OrderBy(a => a.PlannedTo ?? a.DateCreated)
            .ToArray();
    }

    private static IQueryable<Activity> Happened(IQueryable<Activity> rows)
        => rows.Where(a => a.ActivityState == ActivityState.CLOSE
            || a.ActivityState == ActivityState.STAY
            || a.ActivityState == ActivityState.NEXT
            || a.ActivityState == ActivityState.LOST
            || a.ActivityState == ActivityState.WON
            || a.ActivityState == ActivityState.SEND);
}
