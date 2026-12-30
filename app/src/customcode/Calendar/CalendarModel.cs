namespace Closeveo;

using System;
using System.Collections.Generic;

public sealed class CalendarEventDraft
{
    public string Subject;
    public DateTime Start;
    public DateTime End;
    public bool IsAllDay;
    public string BodyHtml;
    public string BodyText;
    public string LocationText;
    public List<(string Email, string Name)> Attendees;
    public bool CreateOnlineMeeting;
    public string CategoryName;

    public bool IsPrivate;
    public int? ReminderMinutesBeforeStart;
}

public sealed class CalendarBusyEvent
{
    public string ExternalEventId;
    public string Subject;
    public DateTime Start;
    public DateTime End;
    public bool IsAllDay;
    public bool IsFree;
    public bool IsCancelled;
    public bool SelfDeclined;
}

public sealed class CalendarEventRef
{
    public string ExternalEventId;
    public string ICalUid;
    public string JoinUrl;
    public string WebLink;
    public string ConferenceId;
}

public sealed class CalendarEventSnapshot
{
    public string ExternalEventId;
    public string ICalUid;
    public string Subject;
    public DateTime? Start;
    public DateTime? End;
    public bool IsAllDay;
    public bool IsCancelled;
    public bool IsDeleted;
    public string JoinUrl;
    public string WebLink;
    public string BodyContent;
    public string OrganizerEmail;
    public string OrganizerName;
    public string[] AttendeeEmails;
    public string[] AttendeeNames;
    public string[] AttendeeResponses;
    public string ChangeKey;
}

public enum CalendarLookupStatus
{
    Found = 0,
    NotFound = 1,
    Failed = 2
}

public sealed class CalendarEventLookup
{
    public CalendarLookupStatus Status;
    public CalendarEventSnapshot Snapshot;
    public string ErrorCode;
    public string ErrorMessage;

    public static CalendarEventLookup Found(CalendarEventSnapshot snapshot) =>
        new CalendarEventLookup { Status = CalendarLookupStatus.Found, Snapshot = snapshot };

    public static CalendarEventLookup NotFound() =>
        new CalendarEventLookup { Status = CalendarLookupStatus.NotFound };

    public static CalendarEventLookup Failed(string errorCode, string errorMessage) => new CalendarEventLookup
    {
        Status = CalendarLookupStatus.Failed,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage
    };

    public string Describe() => Status == CalendarLookupStatus.Failed
        ? $"{ErrorCode}: {ErrorMessage}"
        : Status.ToString();
}

public sealed class CalendarResult
{
    public bool Success;
    public string ErrorCode;
    public string ErrorMessage;
    public CalendarEventRef Ref;

    public bool NotFound;

    public static CalendarResult Ok(CalendarEventRef @ref) => new CalendarResult { Success = true, Ref = @ref };

    public static CalendarResult Fail(string errorCode, string errorMessage, bool notFound = false) => new CalendarResult
    {
        Success = false,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage,
        NotFound = notFound
    };
}
