namespace Closeveo;

using System;
using System.Collections.Generic;

public interface ICalendarProvider
{
    ActivityMeetingProvider Provider { get; }

    bool IsEnabled { get; }

    CalendarResult CreateEvent(AppDatabase db, AppUser owner, CalendarEventDraft draft);
    CalendarResult UpdateEvent(AppDatabase db, AppUser owner, string externalEventId, CalendarEventDraft draft);

    CalendarResult DeleteEvent(AppDatabase db, AppUser owner, string externalEventId, bool notifyAttendees = false, string comment = null);

    CalendarEventLookup GetEvent(AppDatabase db, AppUser owner, string externalEventId);

    IReadOnlyList<CalendarEventSnapshot> GetChanges(
        AppDatabase db, AppUser owner, string syncTokenIn, DateTime from, DateTime to,
        out string syncTokenOut, out bool fullResyncRequired);

    IReadOnlyList<CalendarBusyEvent> ListEvents(AppDatabase db, AppUser owner, DateTime from, DateTime to, out string error);
}
