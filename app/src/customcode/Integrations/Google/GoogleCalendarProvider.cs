namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

public sealed class GoogleCalendarProvider : ICalendarProvider
{
    public ActivityMeetingProvider Provider => ActivityMeetingProvider.Google;

    public bool IsEnabled => TenantConfig.AmbientGoogle().Enabled;

    private const string DisabledMessage = "GoogleCalendar.IsEnabled = false";

    private static CalendarResult NotConnected(AppUser owner) =>
        CalendarResult.Fail("NotConnected", GoogleOAuthService.WhyNotConnected(owner)
            ?? App.Translations.Calendar.GoogleReconnect);

    private static void DropTokenIfUnauthorized(AppUser owner, GoogleCalendarService.GoogleOperationResult result)
    {
        if (result != null && !result.Success && result.Unauthorized)
            GoogleOAuthService.InvalidateCache(owner.Id);
    }

    private static string Description(CalendarEventDraft draft) =>
        !string.IsNullOrWhiteSpace(draft.BodyText)
            ? draft.BodyText
            : Regex.Replace(draft.BodyHtml ?? "", "<[^>]+>", " ").Trim();

    public CalendarResult CreateEvent(AppDatabase db, AppUser owner, CalendarEventDraft draft)
    {
        if (!IsEnabled) return CalendarResult.Fail("Disabled", DisabledMessage);
        var accessToken = GoogleOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) return NotConnected(owner);

        var result = GoogleCalendarService.InsertEventAsync(accessToken, draft.Subject, draft.Start, draft.End, draft.IsAllDay,
            draft.Attendees, Description(draft), draft.CreateOnlineMeeting, draft.LocationText,
            isPrivate: draft.IsPrivate, reminderMinutesBeforeStart: draft.ReminderMinutesBeforeStart).GetAwaiter().GetResult();

        DropTokenIfUnauthorized(owner, result);
        return ToCalendarResult(result);
    }

    public CalendarResult UpdateEvent(AppDatabase db, AppUser owner, string externalEventId, CalendarEventDraft draft)
    {
        if (!IsEnabled) return CalendarResult.Fail("Disabled", DisabledMessage);
        var accessToken = GoogleOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) return NotConnected(owner);

        var result = GoogleCalendarService.PatchEventAsync(accessToken, externalEventId, draft.Subject, draft.Start, draft.End,
            draft.IsAllDay, draft.Attendees, Description(draft), draft.LocationText,
            isPrivate: draft.IsPrivate, reminderMinutesBeforeStart: draft.ReminderMinutesBeforeStart).GetAwaiter().GetResult();

        DropTokenIfUnauthorized(owner, result);
        return ToCalendarResult(result);
    }

    public CalendarResult DeleteEvent(AppDatabase db, AppUser owner, string externalEventId, bool notifyAttendees = false, string comment = null)
    {
        if (!IsEnabled) return CalendarResult.Fail("Disabled", DisabledMessage);
        var accessToken = GoogleOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) return NotConnected(owner);

        var result = GoogleCalendarService.DeleteEventAsync(accessToken, externalEventId, notifyAttendees).GetAwaiter().GetResult();

        DropTokenIfUnauthorized(owner, result);
        return ToCalendarResult(result);
    }

    public CalendarEventLookup GetEvent(AppDatabase db, AppUser owner, string externalEventId)
    {

        if (!IsEnabled) return CalendarEventLookup.Failed("Disabled", DisabledMessage);
        var accessToken = GoogleOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null)
            return CalendarEventLookup.Failed("NotConnected", NotConnected(owner).ErrorMessage);

        var lookup = GoogleCalendarService.GetEventAsync(accessToken, externalEventId).GetAwaiter().GetResult();
        if (lookup == null) return CalendarEventLookup.Failed("UnknownError", "The calendar returned no lookup result.");
        if (lookup.NotFound) return CalendarEventLookup.NotFound();
        if (lookup.Failed)
        {
            if (lookup.Unauthorized) GoogleOAuthService.InvalidateCache(owner.Id);
            return CalendarEventLookup.Failed(lookup.ErrorCode, lookup.ErrorMessage);
        }

        return CalendarEventLookup.Found(ToSnapshot(lookup.Event, fromList: false));
    }

    public IReadOnlyList<CalendarEventSnapshot> GetChanges(AppDatabase db, AppUser owner, string syncTokenIn, DateTime from, DateTime to,
        out string syncTokenOut, out bool fullResyncRequired)
    {
        syncTokenOut = syncTokenIn;
        fullResyncRequired = false;

        if (!IsEnabled)
            throw new InvalidOperationException($"Calendar provider is disabled ({DisabledMessage}).");
        var accessToken = GoogleOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null)
            throw new InvalidOperationException($"NotConnected: {NotConnected(owner).ErrorMessage}");

        var changes = GoogleCalendarService.ListChangesAsync(accessToken, syncTokenIn, from, to).GetAwaiter().GetResult();
        if (changes.Unauthorized)
        {
            GoogleOAuthService.InvalidateCache(owner.Id);
            throw new InvalidOperationException("Google refused the access token (401); the cached token was dropped, the next run refreshes it.");
        }
        if (!string.IsNullOrWhiteSpace(changes.Error))
            throw new InvalidOperationException($"Google calendar read failed: {changes.Error}");

        syncTokenOut = changes.SyncToken;
        fullResyncRequired = changes.FullResyncRequired;
        return changes.Events.Select(e => ToSnapshot(e, fromList: true)).ToList();
    }

    public IReadOnlyList<CalendarBusyEvent> ListEvents(AppDatabase db, AppUser owner, DateTime from, DateTime to, out string error)
    {
        error = null;
        if (!IsEnabled) { error = $"Calendar provider is disabled ({DisabledMessage})."; return null; }
        var accessToken = GoogleOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) { error = NotConnected(owner).ErrorMessage; return null; }

        var (events, readError, unauthorized) = GoogleCalendarService.ListWindowAsync(accessToken, from, to).GetAwaiter().GetResult();
        if (unauthorized) GoogleOAuthService.InvalidateCache(owner.Id);
        error = readError;
        return events;
    }

    private static CalendarResult ToCalendarResult(GoogleCalendarService.GoogleOperationResult result)
    {
        if (result == null)
            return CalendarResult.Fail("UnknownError", App.Translations.Integrations.CalendarReturnedResult);
        if (!result.Success)
            return CalendarResult.Fail(result.ErrorCode, result.ErrorMessage, notFound: result.NotFound);

        var e = result.Event;
        return CalendarResult.Ok(new CalendarEventRef
        {
            ExternalEventId = e?.Id,
            ICalUid = e?.ICalUId,
            JoinUrl = e?.HangoutLink,
            WebLink = e?.HtmlLink,
            ConferenceId = e?.ConferenceId,
        });
    }

    internal static CalendarEventSnapshot ToSnapshot(GoogleCalendarService.GoogleEventInfo e, bool fromList)
    {
        if (fromList && e.IsCancelled)
            return new CalendarEventSnapshot { ExternalEventId = e.Id, IsDeleted = true };

        return new CalendarEventSnapshot
        {
            ExternalEventId = e.Id,
            ICalUid = e.ICalUId,
            Subject = e.Subject,
            Start = e.Start,
            End = e.End,
            IsAllDay = e.IsAllDay,
            IsCancelled = e.IsCancelled,
            IsDeleted = false,
            JoinUrl = e.HangoutLink,
            WebLink = e.HtmlLink,
            BodyContent = e.Description,
            OrganizerEmail = e.OrganizerEmail,
            OrganizerName = e.OrganizerName,
            AttendeeEmails = e.AttendeeEmails,
            AttendeeNames = e.AttendeeNames,
            AttendeeResponses = e.AttendeeResponses,
            ChangeKey = e.ETag,
        };
    }
}
