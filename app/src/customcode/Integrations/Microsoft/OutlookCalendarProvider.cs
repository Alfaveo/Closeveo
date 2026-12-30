namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public sealed class OutlookCalendarProvider : ICalendarProvider
{
    public ActivityMeetingProvider Provider => ActivityMeetingProvider.Microsoft;

    public bool IsEnabled => TenantConfig.AmbientMicrosoft().Enabled;

    private const string DisabledMessage = "MicrosoftInternalApp.IsEnabled = false";

    private static CalendarResult NotConnected(AppUser owner) =>
        CalendarResult.Fail("NotConnected", MicrosoftOAuthService.WhyNotConnected(owner)
            ?? App.Translations.Calendar.MicrosoftReconnect);

    private static void DropTokenIfUnauthorized(AppUser owner, OutlookCalendarService.OutlookOperationResult result)
    {
        if (result != null && !result.Success && result.Unauthorized)
            MicrosoftOAuthService.InvalidateCache(owner.Id);
    }

    public CalendarResult CreateEvent(AppDatabase db, AppUser owner, CalendarEventDraft draft)
    {
        if (!IsEnabled) return CalendarResult.Fail("Disabled", DisabledMessage);

        var accessToken = MicrosoftOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) return NotConnected(owner);

        var result = OutlookCalendarService.CreateOutlookMeetingAsMeAsync(
            accessToken: accessToken,
            subject: draft.Subject,
            startDate: draft.Start,
            endDate: draft.End,
            attendees: draft.Attendees,
            description: draft.BodyHtml ?? "",
            createTeamsMeeting: draft.CreateOnlineMeeting,
            isAllDay: draft.IsAllDay,
            locationText: draft.LocationText,
            categoryName: draft.CategoryName,
            isPrivate: draft.IsPrivate,
            reminderMinutesBeforeStart: draft.ReminderMinutesBeforeStart
        ).GetAwaiter().GetResult();

        DropTokenIfUnauthorized(owner, result);
        return ToCalendarResult(result);
    }

    public CalendarResult UpdateEvent(AppDatabase db, AppUser owner, string externalEventId, CalendarEventDraft draft)
    {
        if (!IsEnabled) return CalendarResult.Fail("Disabled", DisabledMessage);

        var accessToken = MicrosoftOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) return NotConnected(owner);

        var result = OutlookCalendarService.UpdateOutlookMeetingAsMeAsync(
            accessToken: accessToken,
            eventId: externalEventId,
            subject: draft.Subject,
            startDate: draft.Start,
            endDate: draft.End,
            attendees: draft.Attendees,
            description: draft.BodyHtml ?? "",
            createTeamsMeeting: draft.CreateOnlineMeeting,
            isAllDay: draft.IsAllDay,
            locationText: draft.LocationText,
            categoryName: draft.CategoryName,
            isPrivate: draft.IsPrivate,
            reminderMinutesBeforeStart: draft.ReminderMinutesBeforeStart
        ).GetAwaiter().GetResult();

        DropTokenIfUnauthorized(owner, result);
        return ToCalendarResult(result);
    }

    public CalendarResult DeleteEvent(AppDatabase db, AppUser owner, string externalEventId, bool notifyAttendees = false, string comment = null)
    {
        if (!IsEnabled) return CalendarResult.Fail("Disabled", DisabledMessage);

        var accessToken = MicrosoftOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) return NotConnected(owner);

        var result = notifyAttendees
            ? OutlookCalendarService.CancelMeetingAsMeAsync(accessToken, externalEventId, comment).GetAwaiter().GetResult()
            : OutlookCalendarService.DeleteMeetingAsMeAsync(accessToken, externalEventId).GetAwaiter().GetResult();

        DropTokenIfUnauthorized(owner, result);
        return ToCalendarResult(result);
    }

    public CalendarEventLookup GetEvent(AppDatabase db, AppUser owner, string externalEventId)
    {

        if (!IsEnabled) return CalendarEventLookup.Failed("Disabled", DisabledMessage);

        var accessToken = MicrosoftOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null)
            return CalendarEventLookup.Failed("NotConnected", NotConnected(owner).ErrorMessage);

        var lookup = OutlookCalendarService.GetEventAsMeAsync(accessToken, externalEventId).GetAwaiter().GetResult();
        if (lookup == null)
            return CalendarEventLookup.Failed("UnknownError", "The calendar returned no lookup result.");
        if (lookup.NotFound)
            return CalendarEventLookup.NotFound();
        if (lookup.Failed)
        {
            if (lookup.Unauthorized) MicrosoftOAuthService.InvalidateCache(owner.Id);
            return CalendarEventLookup.Failed(lookup.ErrorCode, lookup.ErrorMessage);
        }

        return CalendarEventLookup.Found(ToSnapshot(lookup.Event));
    }

    public IReadOnlyList<CalendarEventSnapshot> GetChanges(
        AppDatabase db, AppUser owner, string syncTokenIn, DateTime from, DateTime to,
        out string syncTokenOut, out bool fullResyncRequired)
    {
        syncTokenOut = syncTokenIn;
        fullResyncRequired = false;

        if (!IsEnabled)
            throw new InvalidOperationException($"Calendar provider is disabled ({DisabledMessage}).");

        var accessToken = MicrosoftOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null)
            throw new InvalidOperationException($"NotConnected: {NotConnected(owner).ErrorMessage}");

        var (events, deltaLink, resyncRequired, unauthorized) = OutlookCalendarService.GetCalendarViewDeltaAsMeAsync(
            accessToken, syncTokenIn, from, to
        ).GetAwaiter().GetResult();

        if (unauthorized)
        {
            MicrosoftOAuthService.InvalidateCache(owner.Id);
            throw new InvalidOperationException("Graph refused the access token (401); the cached token was dropped, the next run refreshes it.");
        }

        syncTokenOut = deltaLink;
        fullResyncRequired = resyncRequired;
        return events.Select(ToSnapshot).ToList();
    }

    public IReadOnlyList<CalendarBusyEvent> ListEvents(AppDatabase db, AppUser owner, DateTime from, DateTime to, out string error)
    {
        error = null;
        if (!IsEnabled) { error = $"Calendar provider is disabled ({DisabledMessage})."; return null; }

        var accessToken = MicrosoftOAuthService.GetValidAccessToken(db, owner);
        if (accessToken == null) { error = NotConnected(owner).ErrorMessage; return null; }

        var (events, readError, unauthorized) = OutlookCalendarService.ListEventsAsMeAsync(accessToken, from, to).GetAwaiter().GetResult();
        if (unauthorized) MicrosoftOAuthService.InvalidateCache(owner.Id);
        error = readError;
        return events;
    }

    private static CalendarResult ToCalendarResult(OutlookCalendarService.OutlookOperationResult result)
    {
        if (result == null)
            return CalendarResult.Fail("UnknownError", App.Translations.Integrations.CalendarReturnedResult);

        if (!result.Success)
            return CalendarResult.Fail(result.ErrorCode, result.ErrorMessage,
                notFound: result.NotFound || result.ErrorCode == "ErrorItemNotFound");

        return CalendarResult.Ok(new CalendarEventRef
        {
            ExternalEventId = result.EventId,
            ICalUid = result.ICalUId,
            JoinUrl = result.JoinUrl,
            WebLink = result.WebLink
        });
    }

    private static CalendarEventSnapshot ToSnapshot(OutlookCalendarService.OutlookEventInfo info)
    {
        if (info.IsRemoved)
        {
            return new CalendarEventSnapshot { ExternalEventId = info.Id, IsDeleted = true };
        }

        return new CalendarEventSnapshot
        {
            ExternalEventId = info.Id,
            ICalUid = info.ICalUId,
            Subject = info.Subject,
            Start = ParseGraphLocalDateTime(info.Start),
            End = ParseGraphLocalDateTime(info.End),
            IsAllDay = info.IsAllDay,
            IsCancelled = info.IsCancelled,
            IsDeleted = false,
            JoinUrl = info.JoinUrl,
            WebLink = info.WebLink,
            BodyContent = info.BodyContent,
            OrganizerEmail = info.OrganizerEmail,
            OrganizerName = info.OrganizerName,
            AttendeeEmails = info.AttendeeEmails,
            AttendeeNames = info.AttendeeNames,
            AttendeeResponses = info.AttendeeResponses,
            ChangeKey = info.ChangeKey
        };
    }

    private static DateTime? ParseGraphLocalDateTime(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : (DateTime?)null;
    }
}
