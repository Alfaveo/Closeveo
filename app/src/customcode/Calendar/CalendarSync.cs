namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

public static class CalendarSync
{
    public sealed class CalendarSyncResult
    {
        public bool Success;
        public string Message;
        public static CalendarSyncResult Ok(string message) => new CalendarSyncResult { Success = true, Message = message };
        public static CalendarSyncResult Fail(string message) => new CalendarSyncResult { Success = false, Message = message };
    }

    private static readonly Regex ActivityDeepLinkRegex =
        new Regex(@"/app/activity-detail/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly TimeSpan DeltaWindowMaxAge = TimeSpan.FromDays(7);
    private static readonly Dictionary<Guid, DateTime> DeltaWindowRotatedAt = new Dictionary<Guid, DateTime>();
    private static readonly object DeltaWindowLock = new object();

    private static bool DeltaWindowIsStale(Guid ownerId)
    {
        lock (DeltaWindowLock)
        {
            if (!DeltaWindowRotatedAt.TryGetValue(ownerId, out var rotatedAt))
            {
                var offset = (uint)ownerId.GetHashCode() / (double)uint.MaxValue;
                rotatedAt = DateTime.UtcNow.AddTicks(-(long)(DeltaWindowMaxAge.Ticks * offset));
                DeltaWindowRotatedAt[ownerId] = rotatedAt;
            }

            return DateTime.UtcNow - rotatedAt >= DeltaWindowMaxAge;
        }
    }

    private static void MarkDeltaWindowRotated(Guid ownerId)
    {
        lock (DeltaWindowLock)
        {
            DeltaWindowRotatedAt[ownerId] = DateTime.UtcNow;
        }
    }

    private const string LegacyErrorPrefix = "Calendar: ";
    private static string CalendarErrorPrefix => App.Translations.Calendar.ErrorPrefix + " ";

    internal static bool IsCalendarError(string message) =>
        message != null
        && (message.StartsWith(LegacyErrorPrefix, StringComparison.Ordinal)
            || Texts.StartsWithAny(message, () => App.Translations.Calendar.ErrorPrefix + " "));

    internal static string WithoutCalendarPrefix(string message) =>
        Texts.ReplacePrefix(message, () => App.Translations.Calendar.ErrorPrefix + " ", () => "")
        ?? (message != null && message.StartsWith(LegacyErrorPrefix, StringComparison.Ordinal) ? message.Substring(LegacyErrorPrefix.Length) : message);

    private static void ClearCalendarError(Activity activity)
    {
        if (IsCalendarError(activity.ErrorMessage))
            activity.ErrorMessage = "";
    }

    public static bool IsCalendarUser(AppUser user) =>
        user != null && user.CreateOutlookEvents && CalendarConnection.IsConnected(user);

    public static bool IsCalendarActivity(Activity activity) =>
        activity != null
        && (activity.Type == ActivityType.Meeting || activity.Type == ActivityType.PhoneCall)
        && activity.PlannedTo.HasValue
        && activity.ActivityState != ActivityState.CANCEL;

    public static bool IsCustomerBooking(Activity activity) =>
        activity != null && activity.MeetingProvider == ActivityMeetingProvider.Other;

    public static string CustomerBookingMessage => CalendarErrorPrefix + App.Translations.Calendar.CustomerBooking;

    public static bool IsOver(Activity activity, DateTime now) =>
        activity == null
        || !activity.PlannedTo.HasValue
        || activity.PlannedTo.Value < now
        || (activity.ActivityState != null && activity.ActivityState != ActivityState.NEW && activity.ActivityState != ActivityState.AI
            && activity.ActivityState != ActivityState.CANCEL);

    public static string OverMessage => CalendarErrorPrefix + App.Translations.Calendar.Over;

    public static bool IsReminderOnly(Activity activity) =>
        activity != null && activity.Type == ActivityType.PhoneCall;

    public static CalendarSyncResult Push(AppDatabase db, Activity activity, Jetveo.Runtime.Api.Data.BusinessUser actor = null, bool allowCreate = true)
    {
        try
        {
            if (actor != null && actor.Id == App.Security.TechnicalUsers.Microsoft.Id)
                return CalendarSyncResult.Fail(App.Translations.Calendar.PushRejectedCalledCalendarTechnical);

            if (!IsCalendarActivity(activity))
                return CalendarSyncResult.Fail(App.Translations.Calendar.NotEligible);

            if (IsCustomerBooking(activity))
                return CalendarSyncResult.Fail(CustomerBookingMessage);
            if (IsOver(activity, DateTime.Now))
                return CalendarSyncResult.Fail(OverMessage);

            var owner = ActivityUtils.SafeAssignedTo(activity);
            if (owner == null)
            {
                activity.ErrorMessage = CalendarErrorPrefix + App.Translations.Calendar.NoOwner;
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            var hasEvent = !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId);

            var provider = hasEvent ? CalendarProviders.For(activity) : CalendarConnection.ProviderFor(owner);
            if (provider == null)
            {
                if (hasEvent)
                    return CalendarSyncResult.Fail(Texts.Format(App.Translations.Calendar.ProviderDisabledOf, activity.MeetingProvider?.Code));
                activity.ErrorMessage = CalendarErrorPrefix + (CalendarConnection.IsConnected(owner)
                    ? Texts.Format(App.Translations.Calendar.CalendarSwitchedOff, CalendarConnection.Name(CalendarConnection.ProviderOf(owner)))
                    : CalendarConnection.WhyNotConnected(owner));
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            if (!CalendarConnection.OutboundEnabled(provider.Provider))
                return CalendarSyncResult.Fail(CalendarErrorPrefix + Texts.Format(App.Translations.Calendar.WritingOff, CalendarConnection.OutboundSwitchName(provider.Provider)));

            if (actor == null && !owner.CreateOutlookEvents)
                return CalendarSyncResult.Fail(CalendarErrorPrefix + App.Translations.Calendar.AutoSendOff);

            if (!CalendarConnection.IsConnected(owner, provider.Provider))
            {
                activity.ErrorMessage = CalendarErrorPrefix + CalendarConnection.WhyNotConnected(owner, provider.Provider);
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            string draftProblem = null;
            if (allowCreate && actor != null && !hasEvent && CalendarInvite.NeedsDraft(activity))
            {
                var drafted = CalendarInvite.Draft(db, activity, overwrite: false);
                if (!drafted.Success)
                    draftProblem = drafted.Message;
            }

            var stamp = ComputeStamp(activity);

            if (!allowCreate)
            {
                if (!hasEvent)
                    return CalendarSyncResult.Fail(CalendarErrorPrefix + App.Translations.Calendar.NoEventYet);

                if (stamp == activity.MeetingSyncStamp && RecordTeam.CalendarAttendees(activity).Count == 0
                    && CalendarInvite.AttendeesOf(activity).Count == 0)
                    return CalendarSyncResult.Ok(App.Translations.Calendar.UpToDate);
            }

            var eventIsGone = false;

            var attendeesStale = false;
            if (hasEvent)
            {
                var lookup = provider.GetEvent(db, owner, activity.MeetingExternalEventId);
                if (lookup == null || lookup.Status == CalendarLookupStatus.Failed)
                {
                    var reason = lookup == null ? "no result" : lookup.Describe();
                    activity.ErrorMessage = CalendarErrorPrefix + Texts.Format(App.Translations.Calendar.NotVerified, reason);
                    App.Log.Error($"CalendarSync.Push({activity.Id}): {activity.ErrorMessage}");
                    return CalendarSyncResult.Fail(activity.ErrorMessage);
                }

                eventIsGone = lookup.Status == CalendarLookupStatus.NotFound
                    || (lookup.Snapshot != null && lookup.Snapshot.IsCancelled);
                if (!eventIsGone && lookup.Snapshot != null)
                    attendeesStale = MissingAttendees(activity, owner, lookup.Snapshot).Count > 0;
            }

            if (stamp == activity.MeetingSyncStamp && !eventIsGone && !attendeesStale)
            {
                if (string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
                    return CalendarSyncResult.Ok(App.Translations.Calendar.UpToDate);

                return CalendarSyncResult.Ok(App.Translations.Calendar.UpToDateEventExists);
            }

            if (eventIsGone && !allowCreate)
            {
                activity.ErrorMessage = CalendarErrorPrefix + App.Translations.Calendar.EventGone;
                App.Log.Warning($"CalendarSync.Push({activity.Id}): {activity.ErrorMessage}");
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            var conference = ConferenceFor(activity, owner, provider.Provider, hasEvent && !eventIsGone);
            string conferenceProblem = conference == VideoConferencing.Kind.None && activity.Type == ActivityType.Meeting && !IsReminderOnly(activity)
                ? VideoConferencing.WhyNone(owner, provider.Provider) : null;
            if (conference == VideoConferencing.Kind.Zoom)
            {
                var zoom = EnsureZoomMeeting(db, activity, owner);
                if (!zoom.Success)
                {
                    conferenceProblem = Texts.Format(App.Translations.Calendar.ZoomNotCreated, zoom.Error);
                    conference = VideoConferencing.Kind.None;
                }
            }

            var draft = BuildDraft(activity, conference);

            CalendarResult result;
            if (!hasEvent || eventIsGone)
            {
                result = provider.CreateEvent(db, owner, draft);
            }
            else
            {
                result = provider.UpdateEvent(db, owner, activity.MeetingExternalEventId, draft);
                if (!result.Success && result.NotFound)
                {
                    if (!allowCreate)
                    {
                        activity.ErrorMessage = CalendarErrorPrefix + App.Translations.Calendar.EventGone;
                        App.Log.Warning($"CalendarSync.Push({activity.Id}): {activity.ErrorMessage}");
                        return CalendarSyncResult.Fail(activity.ErrorMessage);
                    }
                    result = provider.CreateEvent(db, owner, draft);
                }
            }

            if (!result.Success)
            {
                activity.ErrorMessage = CalendarErrorPrefix + $"{result.ErrorCode}: {result.ErrorMessage}";
                App.Log.Error($"CalendarSync.Push({activity.Id}): {activity.ErrorMessage}");
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            activity.MeetingExternalEventId = result.Ref.ExternalEventId ?? "";
            activity.MeetingCalendarId = result.Ref.ICalUid ?? "";
            if (conference == VideoConferencing.Kind.Teams || conference == VideoConferencing.Kind.Meet)
            {

                if (!string.IsNullOrWhiteSpace(result.Ref.JoinUrl)) activity.MeetingOnlineUrl = result.Ref.JoinUrl;
                if (!string.IsNullOrWhiteSpace(result.Ref.ConferenceId)) activity.MeetingConferenceId = result.Ref.ConferenceId;
                if (string.IsNullOrWhiteSpace(activity.MeetingOnlineUrl))
                    conferenceProblem = Texts.Format(App.Translations.Calendar.NoConferenceCreated, VideoConferencing.Name(conference));
            }
            else if (conference == VideoConferencing.Kind.None && !string.IsNullOrWhiteSpace(result.Ref.JoinUrl))
            {
                activity.MeetingOnlineUrl = result.Ref.JoinUrl;
            }
            activity.MeetingConference = string.IsNullOrWhiteSpace(activity.MeetingOnlineUrl) ? VideoConference.NONE : VideoConferencing.EntryOf(conference);
            activity.MeetingOwner = CalendarConnection.CalendarEmail(owner, provider.Provider) ?? "";
            activity.MeetingProvider = provider.Provider;

            if (conference != VideoConferencing.Kind.Zoom)
                activity.MeetingLocationText = draft.LocationText ?? "";
            activity.MeetingSyncStamp = stamp ?? "";
            ClearCalendarError(activity);
            if (conferenceProblem != null)
            {
                activity.ErrorMessage = CalendarErrorPrefix + Texts.Format(App.Translations.Calendar.SentWithoutConference, conferenceProblem);
                App.Log.Warning($"CalendarSync.Push({activity.Id}): {activity.ErrorMessage}");
            }

            db.SaveChangesWithoutEventPropagation();

            if (draftProblem != null)
            {
                App.Log.Warning($"CalendarSync.Push({activity.Id}): sent, but {draftProblem}");
                return CalendarSyncResult.Ok(Texts.Format(App.Translations.Calendar.SentBut, draftProblem));
            }
            return CalendarSyncResult.Ok(App.Translations.Calendar.SentToCalendar);
        }
        catch (Exception ex)
        {
            App.Log.Error($"CalendarSync.Push({activity?.Id}): unexpected error: {ex}");
            try
            {
                activity.ErrorMessage = CalendarErrorPrefix + Texts.Format(App.Translations.Calendar.UnexpectedError, ex.Message);
            }
            catch { }
            return CalendarSyncResult.Fail(App.Translations.Calendar.UnexpectedErrorSeeLog);
        }
    }

    public static CalendarSyncResult Unpush(AppDatabase db, Activity activity)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
                return CalendarSyncResult.Ok(App.Translations.Calendar.NoEventCreated);

            if (IsCustomerBooking(activity))
                return CalendarSyncResult.Fail(CustomerBookingMessage);

            if (!activity.PlannedTo.HasValue || activity.PlannedTo.Value < DateTime.Now)
                return CalendarSyncResult.Fail(OverMessage);

            var provider = CalendarProviders.For(activity);
            if (provider == null)
                return CalendarSyncResult.Fail(App.Translations.Calendar.ProviderDisabled);

            if (!CalendarConnection.OutboundEnabled(provider.Provider))
                return CalendarSyncResult.Fail(CalendarErrorPrefix + Texts.Format(App.Translations.Calendar.WritingOff, CalendarConnection.OutboundSwitchName(provider.Provider)));

            var owner = ActivityUtils.SafeAssignedTo(activity);
            if (owner == null)
            {
                activity.ErrorMessage = CalendarErrorPrefix + App.Translations.Calendar.NoOwnerToken;
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            if (!CalendarConnection.IsConnected(owner, provider.Provider))
            {
                activity.ErrorMessage = CalendarErrorPrefix + CalendarConnection.WhyNotConnected(owner, provider.Provider);
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            var hasAttendees = !IsReminderOnly(activity) && (
                !string.IsNullOrWhiteSpace(activity.Contact?.Email)
                || !string.IsNullOrWhiteSpace(activity.Deal?.Contact?.Email)
                || RecordTeam.CalendarAttendees(activity).Count > 0
                || CalendarInvite.CustomerAttendees(activity).Count > 0);

            var result = provider.DeleteEvent(db, owner, activity.MeetingExternalEventId,
                notifyAttendees: hasAttendees,

                comment: Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Calendar.CancelledInCrm));

            if (!result.Success && !result.NotFound)
            {
                activity.ErrorMessage = CalendarErrorPrefix + Texts.Format(App.Translations.Calendar.CancelFailed, $"{result.ErrorCode}: {result.ErrorMessage}");
                App.Log.Error($"CalendarSync.Unpush({activity.Id}): {activity.ErrorMessage}");
                return CalendarSyncResult.Fail(activity.ErrorMessage);
            }

            if (VideoConferencing.Of(activity) == VideoConferencing.Kind.Zoom && !string.IsNullOrWhiteSpace(activity.MeetingConferenceId))
            {
                var zoom = ZoomMeetingService.Delete(db, owner, activity.MeetingConferenceId);
                if (!zoom.Success)
                    App.Log.Warning($"CalendarSync.Unpush({activity.Id}): the Zoom meeting {activity.MeetingConferenceId} was not deleted: {zoom.Error}");
            }

            activity.MeetingExternalEventId = "";
            activity.MeetingCalendarId = "";
            activity.MeetingOnlineUrl = "";
            activity.MeetingConferenceId = "";
            activity.MeetingConference = VideoConference.NONE;
            activity.MeetingSyncStamp = "";
            ClearCalendarError(activity);

            db.SaveChangesWithoutEventPropagation();

            return CalendarSyncResult.Ok(App.Translations.Calendar.RemovedFromCalendar);
        }
        catch (Exception ex)
        {
            App.Log.Error($"CalendarSync.Unpush({activity?.Id}): unexpected error: {ex}");
            return CalendarSyncResult.Fail(App.Translations.Calendar.UnexpectedErrorSeeLog);
        }
    }

    internal static VideoConferencing.Kind ConferenceFor(Activity activity, AppUser owner, ActivityMeetingProvider calendar, bool existingEvent)
    {
        if (activity == null || activity.Type != ActivityType.Meeting || IsReminderOnly(activity))
            return VideoConferencing.Kind.None;
        if (existingEvent && activity.MeetingConference != null && activity.MeetingConference != VideoConference.NONE)
            return VideoConferencing.Of(activity);
        return VideoConferencing.For(owner, calendar);
    }

    private static ZoomMeetingService.ZoomResult EnsureZoomMeeting(AppDatabase db, Activity activity, AppUser owner)
    {
        var start = activity.PlannedTo.Value;
        var end = ResolveEnd(activity) ?? start.AddMinutes(30);
        var known = VideoConferencing.Of(activity) == VideoConferencing.Kind.Zoom && !string.IsNullOrWhiteSpace(activity.MeetingConferenceId);
        if (known)
        {
            var moved = ZoomMeetingService.Update(db, owner, activity.MeetingConferenceId, activity.Name, start, end);
            if (moved.Success || !moved.NotFound)
                return moved;
        }
        var created = ZoomMeetingService.Create(db, owner, activity.Name, start, end);
        if (created.Success)
        {
            activity.MeetingConferenceId = created.MeetingId;
            activity.MeetingOnlineUrl = created.JoinUrl;
            activity.MeetingConference = VideoConference.ZOOM;
        }
        return created;
    }

    public static CalendarEventDraft BuildDraft(Activity activity) => BuildDraft(activity, null);

    public static CalendarEventDraft BuildDraft(Activity activity, VideoConferencing.Kind? conference)
    {
        var start = activity.PlannedTo ?? throw new InvalidOperationException("BuildDraft requires PlannedTo to be set.");
        var end = ResolveEnd(activity) ?? start.AddMinutes(30);

        using var language = Texts.For(activity.Tenant ?? activity.Deal?.Tenant);

        if (IsReminderOnly(activity))
        {
            var deepLink = App.Urls.Pages.Activity_detail.Generate(activity);
            var bodyHtml = $"<p><a href=\"{deepLink}\">{System.Net.WebUtility.HtmlEncode(App.Translations.Calendar.OpenInCrm)}</a></p>";
            var (name, phone) = WhoToCall(activity);
            var who = string.Join(", ", new[] { name, phone }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return new CalendarEventDraft
            {
                Subject = activity.Name,
                Start = start,
                End = end,
                IsAllDay = activity.PlannedToAllDay,
                BodyHtml = bodyHtml + (who.Length > 0 ? $"<p>{System.Net.WebUtility.HtmlEncode(who)}</p>" : ""),
                BodyText = $"{App.Translations.Calendar.OpenInCrm}: {deepLink}" + (who.Length > 0 ? "\n" + who : ""),
                LocationText = "",
                Attendees = new List<(string Email, string Name)>(),
                CreateOnlineMeeting = false,
                CategoryName = "CRM",
                IsPrivate = true,
                ReminderMinutesBeforeStart = CallReminderMinutes,
            };
        }

        var kind = conference ?? (activity.MeetingConference != null && activity.MeetingConference != VideoConference.NONE
            ? VideoConferencing.Of(activity)
            : activity.Type == ActivityType.Meeting ? VideoConferencing.Kind.Teams : VideoConferencing.Kind.None);

        var native = kind == VideoConferencing.Kind.Teams || kind == VideoConferencing.Kind.Meet;
        var joinUrl = kind == VideoConferencing.Kind.None ? null : activity.MeetingOnlineUrl;
        var (joinHtml, joinText) = VideoConferencing.InvitationBlock(kind, joinUrl);
        var location = activity.MeetingLocationText;
        if (kind == VideoConferencing.Kind.Zoom && string.IsNullOrWhiteSpace(location))
            location = "Zoom";

        var (inviteHtml, inviteText) = CalendarInvite.Body(activity);

        return new CalendarEventDraft
        {
            Subject = EventSubject(activity),
            Start = start,
            End = end,
            IsAllDay = activity.PlannedToAllDay,
            BodyHtml = inviteHtml + joinHtml,
            BodyText = string.Join("\n\n", new[] { inviteText, joinText }.Where(x => !string.IsNullOrWhiteSpace(x))),
            LocationText = location,
            Attendees = ResolveAttendees(activity, ActivityUtils.SafeAssignedTo(activity)),
            CreateOnlineMeeting = native,
            CategoryName = "CRM"
        };
    }

    public const int CallReminderMinutes = 5;

    private static (string Name, string Phone) WhoToCall(Activity activity)
    {
        if (activity.Contact != null && (!string.IsNullOrWhiteSpace(activity.Contact.Phone) || !string.IsNullOrWhiteSpace(activity.Contact.Name)))
            return (CalendarInvite.FullName(activity.Contact), activity.Contact.Phone);
        if (activity.Deal?.Contact != null)
            return (CalendarInvite.FullName(activity.Deal.Contact), activity.Deal.Contact.Phone);
        return (null, null);
    }

    private static List<(string Email, string Name)> ResolveAttendees(Activity activity, AppUser owner)
    {
        var own = OwnAddresses(owner);
        var result = CalendarInvite.CustomerAttendees(activity).Where(a => !own.Contains(a.Email)).ToList();

        foreach (var member in RecordTeam.CalendarAttendees(activity))
            if (!own.Contains(member.Email) && !result.Any(r => string.Equals(r.Email, member.Email, StringComparison.OrdinalIgnoreCase)))
                result.Add(member);
        return result;
    }

    private static HashSet<string> OwnAddresses(AppUser owner)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (owner == null)
            return set;
        foreach (var a in new[] { CalendarConnection.CalendarEmail(owner), owner.MicrosoftEmail, owner.GoogleEmail, owner.Email })
            if (!string.IsNullOrWhiteSpace(a))
                set.Add(a.Trim());
        return set;
    }

    public static List<string> MissingAttendees(Activity activity, AppUser owner, CalendarEventSnapshot snapshot)
    {
        if (IsReminderOnly(activity))
            return new List<string>();
        var present = new HashSet<string>(snapshot?.AttendeeEmails ?? new string[0], StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(snapshot?.OrganizerEmail))
            present.Add(snapshot.OrganizerEmail.Trim());
        foreach (var a in OwnAddresses(owner))
            present.Add(a);
        return RecordTeam.CalendarAttendees(activity).Select(a => a.Email)
            .Concat(CalendarInvite.AttendeesOf(activity).Select(c => (c.Email ?? "").Trim()).Where(e => e.Length > 0))
            .Where(e => !present.Contains(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string EventSubject(Activity activity) =>
        IsReminderOnly(activity) ? activity.Name ?? "" : CalendarInvite.SubjectOf(activity);

    private static DateTime? ResolveEnd(Activity activity)
    {
        if (activity.PlannedEnd.HasValue) return activity.PlannedEnd;
        if (!activity.PlannedTo.HasValue) return null;
        var minutes = activity.Duration > 0 ? (double)activity.Duration : 30;
        return activity.PlannedTo.Value.AddMinutes(minutes);
    }

    public static string ComputeStamp(Activity activity) =>
        ComputeStamp(activity.PlannedTo, ResolveEnd(activity), EventSubject(activity), activity.PlannedToAllDay);

    public static string ComputeStamp(CalendarEventSnapshot snapshot) =>
        ComputeStamp(snapshot.Start, snapshot.End, snapshot.Subject, snapshot.IsAllDay);

    private static string ComputeStamp(DateTime? start, DateTime? end, string subject, bool isAllDay) =>
        $"{FormatStampPart(start)}|{FormatStampPart(end)}|{(isAllDay ? 1 : 0)}|{ShortHash(subject ?? "")}";

    private static string FormatStampPart(DateTime? dt) => dt.HasValue ? dt.Value.ToString("yyyyMMddTHHmm") : "";

    private static string ShortHash(string s)
    {
        using var md5 = MD5.Create();
        var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    public static Guid? TryExtractActivityId(string bodyContent)
    {
        if (string.IsNullOrWhiteSpace(bodyContent)) return null;
        var match = ActivityDeepLinkRegex.Match(bodyContent);
        if (!match.Success) return null;
        return Guid.TryParse(match.Groups[1].Value, out var id) ? id : (Guid?)null;
    }

    public static Dictionary<string, int> PullAndReconcile(AppDatabase db, AppUser owner)
    {
        var counts = new Dictionary<string, int>
        {
            ["L1"] = 0,
            ["L2"] = 0,
            ["L3"] = 0,
            ["L4"] = 0,
            ["Ambiguous"] = 0,
            ["Declined"] = 0,
            ["Orphan"] = 0,
            ["Filtered"] = 0,
            ["Echo"] = 0,
            ["Ignored"] = 0,
            ["Past"] = 0,
            ["NotConnected"] = 0
        };

        if (owner == null)
            return counts;

        var mailbox = CalendarConnection.CalendarEmail(owner) ?? owner.Email;
        var provider = CalendarConnection.ProviderFor(owner);
        if (provider == null)
        {
            counts["NotConnected"] = 1;
            App.Log.Warning($"CalendarSync.PullAndReconcile({mailbox}): SKIPPED - "
                + (CalendarConnection.WhyNotConnected(owner) ?? "the calendar of this provider is switched off on this instance") + ".");
            return counts;
        }

        var from = DateTime.Now.AddDays(-7);
        var to = DateTime.Now.AddDays(90);

        var storedDeltaLink = CalendarConnection.ReadCursor(owner, provider.Provider);
        var deltaLinkIn = storedDeltaLink;
        if (!string.IsNullOrWhiteSpace(deltaLinkIn) && DeltaWindowIsStale(owner.Id))
        {
            App.Log.Info($"CalendarSync.PullAndReconcile({mailbox}): the delta window is older than "
                + $"{DeltaWindowMaxAge.TotalDays:0} days, taking a fresh one (one full pass).");
            deltaLinkIn = null;
        }

        IReadOnlyList<CalendarEventSnapshot> snapshots;
        string newToken;
        bool fullResyncRequired;
        try
        {
            snapshots = provider.GetChanges(db, owner, deltaLinkIn, from, to, out newToken, out fullResyncRequired);
        }
        catch (Exception ex)
        {
            App.Log.Error($"CalendarSync.PullAndReconcile({mailbox}): {ex}");
            return counts;
        }

        if (fullResyncRequired)
        {
            App.Log.Warning($"CalendarSync.PullAndReconcile({mailbox}): the calendar refused the stored "
                + "sync cursor (the sync state expired), it was dropped and a full window was taken instead.");
        }

        var acquiredToken = !string.IsNullOrWhiteSpace(newToken);

        if ((string.IsNullOrWhiteSpace(deltaLinkIn) || fullResyncRequired) && acquiredToken)
            MarkDeltaWindowRotated(owner.Id);

        CalendarConnection.WriteCursor(owner, provider.Provider, acquiredToken
            ? newToken
            : (fullResyncRequired ? "" : storedDeltaLink ?? ""));
        db.SaveChangesWithoutEventPropagation();

        var ourDomains = CalendarInvite.OurDomains(db);

        var applyInbound = owner.CalendarInboundApply;

        var now = DateTime.Now;

        foreach (var snapshot in snapshots)
        {
            if (snapshot.IsDeleted)
            {
                var deletedMatch = string.IsNullOrWhiteSpace(snapshot.ExternalEventId) ? null
                    : db.ActivitySet.FirstOrDefault(a => a.MeetingExternalEventId == snapshot.ExternalEventId);
                if (deletedMatch == null) { counts["Ignored"]++; continue; }
                if (IsOver(deletedMatch, now)) { counts["Past"]++; continue; }
                ReportCalendarCancellation(db, deletedMatch, snapshot, owner, applyInbound);
                counts["L1"]++;
                continue;
            }

            if (snapshot.Start.HasValue && snapshot.Start.Value < now)
            {
                counts["Past"]++;
                continue;
            }

            var linked = string.IsNullOrWhiteSpace(snapshot.ExternalEventId) ? null
                : db.ActivitySet.FirstOrDefault(a => a.MeetingExternalEventId == snapshot.ExternalEventId);

            if (linked != null && IsOver(linked, now))
            {
                counts["Past"]++;
                continue;
            }

            if (linked != null)
            {
                var declined = DeclinedExternalAttendees(snapshot, ourDomains);
                if (declined.Length > 0 && CreateDeclineTask(db, owner, linked, snapshot, declined))
                    counts["Declined"]++;
            }

            if (linked != null && !string.IsNullOrWhiteSpace(linked.MeetingSyncStamp)
                && ComputeStamp(snapshot) == linked.MeetingSyncStamp)
            {
                counts["Echo"]++;
                continue;
            }

            var (matched, level, ambiguous) = MatchActivityWithLevel(db, snapshot);
            if (matched != null)
            {
                if (IsOver(matched, now))
                {
                    counts["Past"]++;
                    continue;
                }
                counts[level]++;
                ApplyInboundChanges(db, matched, snapshot, owner, applyInbound);
                continue;
            }

            if (ambiguous)
            {
                counts["Ambiguous"]++;
                continue;
            }

            var externalAttendees = Participants(snapshot)
                .Where(e => e.Contains('@'))
                .Where(e => !ourDomains.Contains(e.Substring(e.IndexOf('@') + 1).ToLowerInvariant()))
                .ToArray();

            if (externalAttendees.Length == 0)
            {
                counts["Filtered"]++;
                continue;
            }

            counts["Orphan"]++;
            App.Log.Info($"CalendarSync ad-hoc: event '{snapshot.Subject}' ({snapshot.Start:yyyy-MM-dd HH:mm}) with external attendees "
                + $"{string.Join(",", externalAttendees)} has no matching activity.");

            CreateOrphanActivity(db, owner, snapshot, externalAttendees);
        }

        db.SaveChangesWithoutEventPropagation();

        return counts;
    }

    public static Dictionary<string, int> PullAll(AppDatabase db)
    {
        var users = db.AppUserSet
            .Where(u => u.CreateOutlookEvents)
            .ToArray();

        var totals = new Dictionary<string, int> { ["L1"] = 0, ["L2"] = 0, ["L3"] = 0, ["L4"] = 0, ["Orphan"] = 0, ["Filtered"] = 0, ["Echo"] = 0, ["Ignored"] = 0, ["Past"] = 0, ["NotConnected"] = 0 };

        foreach (var user in users)
        {

            var tenant = user.HomeTenant ?? user.CurrentTenant;
            if (InboundAuth.IsSuspended(db, tenant))
                continue;
            Dictionary<string, int> counts;
            using (TenantRun.Enter(tenant))
                counts = PullAndReconcile(db, user);
            foreach (var kv in counts)
            {
                if (!totals.ContainsKey(kv.Key)) totals[kv.Key] = 0;
                totals[kv.Key] += kv.Value;
            }

            App.Log.Info($"PullCalendars({CalendarConnection.CalendarEmail(user) ?? user.Email}): " + string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}")));
        }

        var summary = string.Join(", ", totals.Select(kv => $"{kv.Key}={kv.Value}"));
        if (totals["NotConnected"] > 0)
            App.Log.Warning($"PullCalendars: {users.Length} users, {totals["NotConnected"]} NOT connected (see the per-user lines above), {summary}");
        else
            App.Log.Info($"PullCalendars: {users.Length} users, {summary}");

        EngineQueue.Note($"{users.Length} users, {summary}");
        return totals;
    }

    public static void HandleWebhookNotification(AppDatabase db, string changeType, string externalEventId)
    {
        WebhookHistory webhookRow = null;
        try
        {
            webhookRow = WebhookLog.Start(db, WebhookLog.SourceMicrosoftCalendar, externalEventId ?? "", changeType ?? "");

            if (string.IsNullOrWhiteSpace(externalEventId))
            {
                WebhookLog.Finish(db, webhookRow, "Ignored: missing ResourceId");
                return;
            }

            var activity = db.ActivitySet.FirstOrDefault(a => a.MeetingExternalEventId == externalEventId);
            if (activity == null)
            {
                App.Log.Info($"CalendarSync webhook: {changeType} for {externalEventId}, no matching activity.");
                WebhookLog.Finish(db, webhookRow, "No matching activity");
                return;
            }

            using var tenantScope = TenantRun.Enter(TenantConfig.TenantIdOf(activity));

            if (IsOver(activity, DateTime.Now))
            {
                WebhookLog.Finish(db, webhookRow, "Ignored: the meeting is over or the activity is closed", activity);
                return;
            }

            var owner = ActivityUtils.SafeAssignedTo(activity);
            var applyInbound = owner != null && owner.CalendarInboundApply;

            if (changeType == "deleted")
            {
                var tombstone = new CalendarEventSnapshot { ExternalEventId = externalEventId, IsDeleted = true };
                ReportCalendarCancellation(db, activity, tombstone, owner, applyInbound);
                if (applyInbound) db.SaveChangesWithoutEventPropagation();
                WebhookLog.Finish(db, webhookRow, applyInbound ? "Deleted in Outlook" : "Log-only: deleted in Outlook", activity);
                return;
            }

            if (activity.MeetingProvider == ActivityMeetingProvider.Google)
            {
                WebhookLog.Finish(db, webhookRow, "Not a Microsoft event", activity);
                return;
            }

            var provider = CalendarProviders.For(activity);
            if (provider == null)
            {
                WebhookLog.Finish(db, webhookRow, "Provider disabled", activity);
                return;
            }

            if (owner == null || !MicrosoftOAuthService.IsConnected(owner))
            {
                App.Log.Warning($"CalendarSync webhook: activity {activity.Id} has no connected Microsoft mailbox owner, skipping.");
                WebhookLog.Finish(db, webhookRow, "Missing mailbox owner", activity);
                return;
            }

            var lookup = provider.GetEvent(db, owner, externalEventId);
            if (lookup == null || lookup.Status != CalendarLookupStatus.Found)
            {
                var reason = lookup == null ? "no result" : lookup.Describe();
                App.Log.Warning($"CalendarSync webhook: GetEvent({externalEventId}) for {owner.MicrosoftEmail} returned nothing ({reason}).");
                WebhookLog.Finish(db, webhookRow, "GetEvent returned nothing", activity);
                return;
            }

            var snapshot = lookup.Snapshot;

            if (!string.IsNullOrWhiteSpace(activity.MeetingSyncStamp) && ComputeStamp(snapshot) == activity.MeetingSyncStamp)
            {
                WebhookLog.Finish(db, webhookRow, "Echo", activity);
                return;
            }

            ApplyInboundChanges(db, activity, snapshot, owner, applyInbound);
            if (applyInbound) db.SaveChangesWithoutEventPropagation();

            WebhookLog.Finish(db, webhookRow, applyInbound ? "Processed" : "Log-only", activity);
        }
        catch (Exception ex)
        {
            App.Log.Error($"CalendarSync.HandleWebhookNotification({changeType}, {externalEventId}): {ex}");
            if (webhookRow != null)
                WebhookLog.Finish(db, webhookRow, WebhookLog.Error(ex.Message));
        }
    }

    private static (Activity Activity, string Level, bool Ambiguous) MatchActivityWithLevel(AppDatabase db, CalendarEventSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.ICalUid))
        {
            var byIcal = db.ActivitySet.FirstOrDefault(a => a.MeetingCalendarId == snapshot.ICalUid);
            if (byIcal != null) return (byIcal, "L1", false);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ExternalEventId))
        {
            var byExternal = db.ActivitySet.FirstOrDefault(a => a.MeetingExternalEventId == snapshot.ExternalEventId);
            if (byExternal != null) return (byExternal, "L2", false);
        }

        var deepLinkId = TryExtractActivityId(snapshot.BodyContent);
        if (deepLinkId.HasValue)
        {
            var byDeepLink = db.ActivitySet.FirstOrDefault(a => a.Id == deepLinkId.Value);
            if (byDeepLink != null) return (byDeepLink, "L3", false);
        }

        var participants = Participants(snapshot);
        if (participants.Length > 0 && snapshot.Start.HasValue)
        {
            var emails = participants
                .Select(e => e.Trim().ToLowerInvariant())
                .ToArray();

            var from = snapshot.Start.Value.AddDays(-14);
            var to = snapshot.Start.Value.AddDays(14);

            var candidates = db.ActivitySet
                .Where(a => a.PlannedTo.HasValue && a.PlannedTo.Value >= from && a.PlannedTo.Value <= to
                    && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Note)
                    && a.ActivityState != ActivityState.CANCEL
                    && string.IsNullOrWhiteSpace(a.MeetingExternalEventId))
                .AsEnumerable()
                .Where(a => a.Type != ActivityType.Note
                    || (MeetingBookingUtils.IsHiddenBooking(a) && a.ActivityState == ActivityState.NEW
                        && a.PreviousActivity == null))

                .Where(a => !(a.Type == ActivityType.PhoneCall && !string.IsNullOrWhiteSpace(snapshot.JoinUrl)
                    && string.IsNullOrWhiteSpace(a.MeetingCalendarId)))
                .Where(a =>
                {
                    var candidateEmails = new[] { a.Contact?.Email, a.Deal?.Contact?.Email }
                        .Where(e => !string.IsNullOrWhiteSpace(e))
                        .Select(e => e.Trim().ToLowerInvariant());
                    return candidateEmails.Any(e => emails.Contains(e));
                })
                .ToArray();

            var sameStart = candidates
                .Where(a => Math.Abs((a.PlannedTo.Value - snapshot.Start.Value).TotalSeconds) < 60)
                .ToArray();
            var picked = sameStart.Length > 0 ? sameStart : candidates;
            var tier = sameStart.Length > 0 ? "same start" : "+-14 days";

            if (picked.Length == 1) return (picked[0], "L4", false);
            if (picked.Length > 1)
            {

                App.Log.Warning($"CalendarSync.MatchActivity: {picked.Length} candidates ({tier}) for event "
                    + $"{snapshot.ExternalEventId} '{snapshot.Subject}' ({snapshot.Start:yyyy-MM-dd HH:mm}) "
                    + $"(attendees {string.Join(",", emails)}), not matched - ambiguity is not guessed: "
                    + string.Join("; ", picked.Select(a => $"{a.Id} '{a.Name}' {a.PlannedTo:yyyy-MM-dd HH:mm}")));
                return (null, null, true);
            }
        }

        return (null, null, false);
    }

    private static void ReportCalendarCancellation(AppDatabase db, Activity activity, CalendarEventSnapshot snapshot,
        AppUser owner, bool applyInbound)
    {
        var what = snapshot.IsDeleted ? "deleted in" : "cancelled in";

        if (!AiOwnership.IsOpen(activity.ActivityState))
        {
            App.Log.Info($"CalendarSync: event {what} the calendar, activity {activity.Id} is no longer NEW, logging only.");
            return;
        }

        if (!applyInbound)
        {
            App.Log.Info($"CalendarSync [log-only]: activity {activity.Id} ('{activity.Name}'), event {what} the calendar, would ask the rep.");
            return;
        }

        var mailbox = !string.IsNullOrWhiteSpace(activity.MeetingOwner) ? activity.MeetingOwner : CalendarConnection.CalendarEmail(owner);

        if (snapshot.IsDeleted)
        {
            activity.MeetingExternalEventId = "";
            activity.MeetingOwner = "";
            activity.MeetingSyncStamp = "";
        }

        CreateCalendarCancellationTask(db, owner, activity, snapshot.IsDeleted, mailbox);
    }

    private static bool IsForeignAttendeeCopy(Activity activity, CalendarEventSnapshot snapshot, AppUser owner)
    {
        if (owner == null) return false;

        var assignee = ActivityUtils.SafeAssignedTo(activity);
        if (assignee != null && assignee.Id == owner.Id) return false;

        var organizer = snapshot.OrganizerEmail?.Trim();
        if (string.IsNullOrWhiteSpace(organizer)) return true;

        return !string.Equals(organizer, CalendarConnection.CalendarEmail(owner), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(organizer, owner.MicrosoftEmail?.Trim(), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(organizer, owner.Email?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyInboundChanges(AppDatabase db, Activity activity, CalendarEventSnapshot snapshot, AppUser owner, bool applyInbound)
    {
        var boundToThisEvent = !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId)
            && activity.MeetingExternalEventId == snapshot.ExternalEventId;
        var foreignCopy = !boundToThisEvent && IsForeignAttendeeCopy(activity, snapshot, owner);

        if (foreignCopy && !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
        {
            App.Log.Info($"CalendarSync: event '{snapshot.Subject}' in {CalendarConnection.CalendarEmail(owner)} is an invited colleague's copy "
                + $"and activity {activity.Id} is paired with its own event, ignoring the copy.");
            return;
        }

        var actions = new List<string>();

        if (snapshot.IsCancelled)
        {
            ReportCalendarCancellation(db, activity, snapshot, owner, applyInbound);
        }
        else if (snapshot.Start.HasValue && activity.PlannedTo.HasValue && snapshot.Start.Value != activity.PlannedTo.Value)
        {
            if (AiOwnership.IsOpen(activity.ActivityState))
            {
                actions.Add($"PlannedTo {activity.PlannedTo:yyyy-MM-dd HH:mm} -> {snapshot.Start:yyyy-MM-dd HH:mm}");
                if (applyInbound)
                {
                    activity.PlannedTo = snapshot.Start;
                    activity.PlannedEnd = snapshot.End;
                    if (snapshot.End.HasValue)
                        activity.Duration = (decimal)(snapshot.End.Value - snapshot.Start.Value).TotalMinutes;

                    activity.AutoScheduled = false;
                }
            }
            else
            {

                App.Log.Info($"CalendarSync: meeting {activity.Id} moved in the calendar after the activity was closed, leaving PlannedTo unchanged.");
            }
        }

        var eventSubject = EventSubject(activity);
        if (!foreignCopy && !snapshot.IsCancelled
            && !string.IsNullOrWhiteSpace(snapshot.Subject) && snapshot.Subject != eventSubject)
        {
            var nameStillMatchesLastPush = !string.IsNullOrWhiteSpace(activity.MeetingSyncStamp)
                && activity.MeetingSyncStamp.EndsWith("|" + ShortHash(eventSubject));

            if (nameStillMatchesLastPush)
            {
                var field = IsReminderOnly(activity) ? "Name" : "CalendarSubject";
                actions.Add($"{field} '{eventSubject}' -> '{snapshot.Subject}'");
                if (applyInbound)
                {
                    if (IsReminderOnly(activity)) activity.Name = snapshot.Subject;
                    else activity.CalendarSubject = snapshot.Subject;
                }
            }
            else
            {
                App.Log.Info($"CalendarSync: subject of event {activity.Id} differs, but the title was edited in the CRM, leaving it unchanged.");
            }
        }

        if (applyInbound && !snapshot.IsCancelled && !IsReminderOnly(activity))
        {
            var taken = CalendarInvite.TakeParticipants(db, activity,
                Participants(snapshot).Select(e => (e, AttendeeName(snapshot, e))), owner, CalendarInvite.OurDomains(db));
            if (taken.Count > 0)
                App.Log.Info($"CalendarSync: event '{snapshot.Subject}' -> activity {activity.Id}: {string.Join(", ", taken)}.");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.JoinUrl) && snapshot.JoinUrl != activity.MeetingOnlineUrl && applyInbound)
            activity.MeetingOnlineUrl = snapshot.JoinUrl;

        if (string.IsNullOrWhiteSpace(activity.MeetingCalendarId) && !string.IsNullOrWhiteSpace(snapshot.ICalUid))
            activity.MeetingCalendarId = snapshot.ICalUid;

        if (foreignCopy)
        {
            App.Log.Info($"CalendarSync: event '{snapshot.Subject}' in {CalendarConnection.CalendarEmail(owner)} is a copy of a meeting organized by "
                + $"{snapshot.OrganizerEmail}, activity {activity.Id} ('{activity.Name}') takes its time and join link but is not paired with it"
                + (actions.Count > 0 ? $": {string.Join("; ", actions)}{(applyInbound ? "" : " [log-only]")}" : "."));
            return;
        }

        var pairedNow = false;
        if (string.IsNullOrWhiteSpace(activity.MeetingExternalEventId) && !string.IsNullOrWhiteSpace(snapshot.ExternalEventId))
        {
            activity.MeetingExternalEventId = snapshot.ExternalEventId;
            pairedNow = true;
        }

        var mailbox = CalendarConnection.CalendarEmail(owner);
        if ((string.IsNullOrWhiteSpace(activity.MeetingOwner) || pairedNow) && !string.IsNullOrWhiteSpace(mailbox))
            activity.MeetingOwner = mailbox;

        var ownerProvider = CalendarConnection.ProviderOf(owner) ?? ActivityMeetingProvider.Microsoft;
        var currentProvider = activity.MeetingProvider;
        if (currentProvider == null || currentProvider == ActivityMeetingProvider.None
            || (pairedNow && currentProvider != ActivityMeetingProvider.Other && currentProvider != ownerProvider))
            activity.MeetingProvider = ownerProvider;

        if (applyInbound)
        {
            activity.MeetingSyncStamp = ComputeStamp(snapshot);
        }
        else if (actions.Count > 0)
        {
            App.Log.Info($"CalendarSync [log-only]: activity {activity.Id} ('{activity.Name}'): {string.Join("; ", actions)}");
        }
    }

    internal sealed class AttendeeCandidate
    {
        public string Email = "";
        public string Name = "";
        public bool Known;
        public bool HasLiveDeal;
        public bool Rejected;
        public IntakeResolver.Resolution Resolution;
        public InquiryIntakeGuard.Decision Guard;
    }

    internal static AttendeeCandidate PickPrimaryAttendee(IEnumerable<AttendeeCandidate> candidates)
    {
        var list = (candidates ?? Enumerable.Empty<AttendeeCandidate>()).Where(c => c != null).ToList();
        if (list.Count == 0)
            return null;
        return list.FirstOrDefault(c => c.Known && c.HasLiveDeal && !c.Rejected)
            ?? list.FirstOrDefault(c => c.Known && !c.Rejected)
            ?? list.FirstOrDefault(c => !c.Rejected)
            ?? list[0];
    }

    private static void CreateOrphanActivity(AppDatabase db, AppUser owner, CalendarEventSnapshot snapshot, string[] externalAttendees)
    {

        var provider = CalendarConnection.ProviderOf(owner) ?? ActivityMeetingProvider.Microsoft;
        var isGoogle = provider == ActivityMeetingProvider.Google;
        var sourceName = isGoogle ? "Google Calendar" : "Outlook";
        var mailbox = CalendarConnection.CalendarEmail(owner, provider) ?? "";
        var tenant = owner?.HomeTenant ?? owner?.CurrentTenant ?? TenantMatch.TenantOf(db);

        var source = string.IsNullOrWhiteSpace(snapshot.JoinUrl) ? ActivitySource.Outlook
            : isGoogle ? ActivitySource.Meet : ActivitySource.Teams;

        var meetingFrom = Texts.In(tenant, () => isGoogle ? App.Translations.Calendar.MeetingFromGoogle : App.Translations.Calendar.MeetingFromOutlook);

        db.SaveChangesWithoutEventPropagation();

        var ownDomains = MailboxUtils.OurDomains(db);
        var candidates = externalAttendees.Select(email =>
        {
            var attendeeName = AttendeeName(snapshot, email);
            var resolution = IntakeResolver.Resolve(db, tenant, email, null);
            var guard = InquiryIntakeGuard.EvaluateDeterministic(new InquiryIntakeGuard.Candidate
            {
                Name = string.IsNullOrWhiteSpace(attendeeName) ? email : attendeeName,
                Email = email,
                Message = snapshot.Subject ?? "",
                Source = sourceName,
            }, ownDomains);
            return new AttendeeCandidate
            {
                Email = email,
                Name = attendeeName ?? "",
                Known = resolution.Known,
                HasLiveDeal = resolution.LiveDeals.Count > 0,
                Rejected = guard.IsRejected,
                Resolution = resolution,
                Guard = guard,
            };
        }).ToList();

        var chosen = PickPrimaryAttendee(candidates);
        var when = snapshot.Start.HasValue ? snapshot.Start.Value.ToString("d. M. yyyy HH:mm") : "?";
        var baseNote = Texts.In(tenant, () => isGoogle
            ? App.Translations.Calendar.InquiryFromMeetingGoogle
            : App.Translations.Calendar.InquiryFromMeetingOutlook,
            string.IsNullOrWhiteSpace(mailbox) ? owner?.Email ?? "" : mailbox,
            snapshot.Subject, when, string.Join(", ", externalAttendees));

        var pageSetting = CalendarInquirySourceFor(db, snapshot.Subject);

        var placed = IntakePlacement.Place(db, new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Passive,
            Origin = "CalendarSync",
            Tenant = tenant,
            SourceName = sourceName,
            Name = chosen?.Name ?? "",
            Email = chosen?.Email ?? "",
            Title = string.IsNullOrWhiteSpace(chosen?.Email) ? (snapshot.Subject ?? "") : "",
            Subject = snapshot.Subject ?? "",
            Message = baseNote,
            Guard = chosen?.Guard,
            Owner = owner,
            Product = pageSetting?.Product,
            Known = chosen?.Resolution,
        });

        var target = CallLinker.TargetOf(placed);
        if (!target.CreateActivity)
        {
            App.Log.Info($"CalendarSync: event '{snapshot.Subject}' rejected by antispam, nothing stored.");
            return;
        }

        var deal = target.Deal;
        var contact = target.Contact;
        var company = target.Company;

        if (deal != null && snapshot.Start.HasValue && MeetingBookingUtils.HasMeeting(db, deal))
        {
            var hidden = MeetingBookingUtils.RecordHiddenBooking(db, deal, contact, owner, snapshot.Subject,
                snapshot.Start.Value, snapshot.End,
                $"<p><strong>{System.Net.WebUtility.HtmlEncode(meetingFrom)}</strong><br>{System.Net.WebUtility.HtmlEncode(snapshot.Subject ?? "")}</p>",
                a =>
                {
                    a.PlannedToAllDay = snapshot.IsAllDay;
                    a.CalendarSubject = snapshot.Subject ?? "";
                    a.Source = source;
                    a.MeetingCalendarId = snapshot.ICalUid ?? "";
                    a.MeetingExternalEventId = snapshot.ExternalEventId ?? "";
                    a.MeetingOnlineUrl = snapshot.JoinUrl ?? "";
                    a.MeetingSyncStamp = ComputeStamp(snapshot);
                    a.MeetingOwner = mailbox;
                    a.MeetingProvider = provider;
                },
                isGoogle ? "Google Calendar" : "Outlook");
            if (hidden != null)
                return;
        }

        var activity = new Activity
        {
            Type = ActivityType.Meeting,
            Name = ActivityUtils.ComposeActivityName(snapshot.Subject, deal, contact),
            AssignedTo = owner,
            PlannedTo = snapshot.Start,
            PlannedEnd = snapshot.End,
            PlannedToAllDay = snapshot.IsAllDay,

            Source = source,
            Deal = deal,
            Contact = contact,
            Company = company,
            Tenant = tenant,

            CalendarSubject = snapshot.Subject ?? "",
            MeetingCalendarId = snapshot.ICalUid ?? "",
            MeetingExternalEventId = snapshot.ExternalEventId ?? "",
            MeetingOnlineUrl = snapshot.JoinUrl ?? "",
            MeetingSyncStamp = ComputeStamp(snapshot),

            MeetingOwner = mailbox,
            MeetingProvider = provider,
        };
        activity.ActivityState = ActivityState.NEW;

        var setting = deal != null && deal.DealStage == DealStage._0NONE && !MeetingBookingUtils.HasMeeting(db, deal)
            ? pageSetting
            : null;
        var template = setting == null ? null
            : InquiryUtils.EntryTemplatesOf(setting).FirstOrDefault(t => t.Type == ActivityType.Meeting);
        if (template != null)
        {
            activity.DefaultActivity = template;
            activity.Name = ActivityUtils.ComposeActivityName(template.Name, deal, contact);
        }

        ProductFamilyUtils.SeedFromDeal(db, activity);

        var added = db.ActivitySet.Add(activity);
        db.SaveChangesWithoutEventPropagation();

        var taken = CalendarInvite.TakeParticipants(db, added,
            externalAttendees.Select(e => (e, AttendeeName(snapshot, e))), owner, CalendarInvite.OurDomains(db));
        if (taken.Count > 0)
        {
            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"CalendarSync: new activity {added.Id}: {string.Join(", ", taken)}.");
        }

        if (template != null)
        {

            activity.Description = ScriptPersonalization.RenderPlainDescription(activity, template.Description, contact)
                + $"<hr style=\"display:inline-block;width:98%\"><p><strong>{System.Net.WebUtility.HtmlEncode(meetingFrom)}</strong><br>"
                + $"{System.Net.WebUtility.HtmlEncode(snapshot.Subject ?? "")}</p>";
            ActivityEvidence.SetDescriptionBaseline(activity, activity.Description);
            db.SaveChangesWithoutEventPropagation();
            var op = PromptLookup.Live(template.InputPrompt) == null ? null : EngineQueue.DescribeOperationFor(activity);
            if (op != null)
                EngineQueue.EnqueueDescribe(db, activity, op);
        }

        App.Log.Info($"CalendarSync: created activity {activity.Id} for event '{snapshot.Subject}' "
            + $"({placed.Outcome}, deal={deal?.Id}, contact={contact?.Id}"
            + (template != null ? $", template '{template.Name}' from InquirySource '{setting.Name}'" : "") + ").");
    }

    internal static InquirySource CalendarInquirySourceFor(AppDatabase db, string subject)
    {
        var title = (subject ?? "").Split(':')[0].Trim();
        if (title.Length == 0)
            return null;
        var name = $"Outlook / {title}";
        var rows = TenantMatch.InquirySources(db).Where(s => s.Name == name && !s.Archived).ToArray();
        return rows.FirstOrDefault(s => InquiryUtils.EntryTemplatesOf(s).Any()) ?? rows.FirstOrDefault();
    }

    private static string DeclineTaskPrefix => App.Translations.Calendar.DeclineTaskPrefix + " ";

    private const string LegacyDeclineTaskPrefix = "Declined meeting: ";
    private const string OlderDeclineTaskPrefix = "Odmítnutá schůzka: ";

    private static bool HasTaskPrefix(string name, Func<string> prefix, params string[] legacy) =>
        name != null
        && (Texts.StartsWithAny(name, () => prefix() + " ")
            || legacy.Any(p => name.StartsWith(p, StringComparison.Ordinal)));

    private static string[] DeclinedExternalAttendees(CalendarEventSnapshot snapshot, string[] ourDomains)
    {
        if (snapshot.AttendeeEmails == null || snapshot.AttendeeResponses == null)
            return Array.Empty<string>();

        var declined = new List<string>();
        var count = Math.Min(snapshot.AttendeeEmails.Length, snapshot.AttendeeResponses.Length);
        for (var i = 0; i < count; i++)
        {
            var email = (snapshot.AttendeeEmails[i] ?? "").Trim();
            if (!email.Contains('@')) continue;
            if (!string.Equals(snapshot.AttendeeResponses[i], "declined", StringComparison.OrdinalIgnoreCase)) continue;
            if (ourDomains.Contains(email.Substring(email.IndexOf('@') + 1).ToLowerInvariant())) continue;
            declined.Add(email);
        }

        return declined.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool CreateDeclineTask(AppDatabase db, AppUser owner, Activity meeting,
        CalendarEventSnapshot snapshot, string[] decliners)
    {

        if (!AiOwnership.IsOpen(meeting.ActivityState)) return false;
        if (!meeting.PlannedTo.HasValue || meeting.PlannedTo.Value <= DateTime.Now) return false;

        var alreadyOpen = db.ActivitySet
            .Where(a => a.PreviousActivity == meeting && a.Type == ActivityType.Task && a.ActivityState == ActivityState.NEW)
            .Select(a => a.Name)
            .AsEnumerable()
            .Any(n => HasTaskPrefix(n, () => App.Translations.Calendar.DeclineTaskPrefix, LegacyDeclineTaskPrefix, OlderDeclineTaskPrefix));
        if (alreadyOpen) return false;

        var when = snapshot.Start.HasValue ? snapshot.Start.Value.ToString("d. M. yyyy HH:mm") : "?";
        var subject = snapshot.Subject ?? meeting.Name ?? "";

        using var language = Texts.For(meeting.Tenant ?? meeting.Deal?.Tenant);
        var task = new Activity
        {
            Type = ActivityType.Task,
            Name = DeclineTaskPrefix + subject,

            AssignedTo = ActivityUtils.SafeAssignedTo(meeting) ?? owner,
            PlannedTo = DateTime.Now,
            Source = ActivitySource.Outlook,
            Deal = meeting?.Deal,
            Contact = meeting?.Contact,
            PreviousActivity = meeting,
            StepVisibility = StepVisibility.BUSINESS,
            Description = Texts.Format(App.Translations.Calendar.DeclineTask,
                System.Net.WebUtility.HtmlEncode(subject),
                System.Net.WebUtility.HtmlEncode(when),
                System.Net.WebUtility.HtmlEncode(string.Join(", ", decliners))),
        };
        task.ActivityState = ActivityState.NEW;

        db.ActivitySet.Add(task);

        db.SaveChangesWithoutEventPropagation();

        App.Log.Info($"CalendarSync: created task {task.Id} for activity {meeting.Id} ('{meeting.Name}') - "
            + $"declined by {string.Join(", ", decliners)}.");
        return true;
    }

    internal static string RemovedTaskPrefix => App.Translations.Calendar.RemovedTaskPrefix + " ";
    internal static string CancelledTaskPrefix => App.Translations.Calendar.CancelledTaskPrefix + " ";

    private static readonly string[] LegacyCancellationTaskPrefixes =
    {
        "Meeting removed from the calendar: ", "Meeting cancelled in the calendar: ",
        "Meeting removed from Outlook: ", "Meeting cancelled in Outlook: ",
    };

    private static bool CreateCalendarCancellationTask(AppDatabase db, AppUser owner, Activity meeting, bool removed, string mailbox)
    {

        if (!meeting.PlannedTo.HasValue || meeting.PlannedTo.Value <= DateTime.Now)
        {
            App.Log.Info($"CalendarSync: activity {meeting.Id} ('{meeting.Name}') {(removed ? "deleted" : "cancelled")} in the calendar, "
                + "but it is not in the future, no task.");
            return false;
        }

        var alreadyAsked = db.ActivitySet
            .Where(a => a.PreviousActivity == meeting && a.Type == ActivityType.Task)
            .Select(a => a.Name)
            .AsEnumerable()
            .Any(n => HasTaskPrefix(n, () => App.Translations.Calendar.RemovedTaskPrefix, LegacyCancellationTaskPrefixes)
                || HasTaskPrefix(n, () => App.Translations.Calendar.CancelledTaskPrefix));
        if (alreadyAsked) return false;

        var assignee = ActivityUtils.SafeAssignedTo(meeting) ?? owner;
        if (assignee == null)
        {
            App.Log.Warning($"CalendarSync: activity {meeting.Id} ('{meeting.Name}') {(removed ? "deleted" : "cancelled")} in the calendar, "
                + "but nobody to give the task to.");
            return false;
        }

        var name = meeting.Name ?? "";
        var when = meeting.PlannedTo.Value.ToString("d. M. yyyy HH:mm");

        var where = string.IsNullOrWhiteSpace(mailbox) ? "the calendar" : "the calendar of " + mailbox;
        using var language = Texts.For(meeting.Tenant ?? meeting.Deal?.Tenant);

        var mailboxSuffix = string.IsNullOrWhiteSpace(mailbox) ? "" : " " + Texts.Format(App.Translations.Calendar.OfMailbox, mailbox);
        var description = Texts.Format(removed ? App.Translations.Calendar.RemovedTask : App.Translations.Calendar.CancelledTask,
            System.Net.WebUtility.HtmlEncode(name),
            System.Net.WebUtility.HtmlEncode(when),
            System.Net.WebUtility.HtmlEncode(mailboxSuffix));

        var task = new Activity
        {
            Type = ActivityType.Task,
            Name = (removed ? RemovedTaskPrefix : CancelledTaskPrefix) + name,
            AssignedTo = assignee,
            PlannedTo = DateTime.Now,
            Source = ActivitySource.Outlook,
            Deal = meeting?.Deal,
            Contact = meeting?.Contact,
            PreviousActivity = meeting,
            StepVisibility = StepVisibility.BUSINESS,
            Description = description,
        };
        task.ActivityState = ActivityState.NEW;

        db.ActivitySet.Add(task);

        db.SaveChangesWithoutEventPropagation();

        App.Log.Info($"CalendarSync: created task {task.Id} for activity {meeting.Id} ('{meeting.Name}') - "
            + $"{(removed ? "deleted" : "cancelled")} in {where}.");
        return true;
    }

    private static string[] Participants(CalendarEventSnapshot snapshot)
    {
        var all = new List<string>(snapshot.AttendeeEmails ?? Array.Empty<string>());
        if (!string.IsNullOrWhiteSpace(snapshot.OrganizerEmail))
            all.Add(snapshot.OrganizerEmail);

        return all
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string AttendeeName(CalendarEventSnapshot snapshot, string email)
    {
        string name = null;

        if (snapshot.AttendeeEmails != null && snapshot.AttendeeNames != null)
        {
            var idx = Array.FindIndex(snapshot.AttendeeEmails, e => string.Equals(e, email, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx < snapshot.AttendeeNames.Length)
                name = snapshot.AttendeeNames[idx];
        }

        if (string.IsNullOrWhiteSpace(name) && string.Equals(snapshot.OrganizerEmail, email, StringComparison.OrdinalIgnoreCase))
            name = snapshot.OrganizerName;

        name = name?.Trim();
        return string.IsNullOrWhiteSpace(name) || string.Equals(name, email, StringComparison.OrdinalIgnoreCase) ? null : name;
    }
}

public static class CalendarPushStatus
{
    public const string NotEligible = "NotEligible";
    public const string Past = "Past";
    public const string Booked = "Booked";
    public const string NotConnected = "NotConnected";
    public const string NotSent = "NotSent";
    public const string Sent = "Sent";
    public const string Changed = "Changed";
    public const string CancelledInCalendar = "CancelledInCalendar";
    public const string Error = "Error";

    public static bool HasEvent(Activity a) => a != null && !string.IsNullOrWhiteSpace(a.MeetingExternalEventId);

    public static bool HasCalendarError(Activity a) => a != null && CalendarSync.IsCalendarError(a.ErrorMessage);

    public static string TimeOf(string stamp)
    {
        if (string.IsNullOrWhiteSpace(stamp)) return "";
        var parts = stamp.Split('|');
        return parts.Length >= 3 ? parts[0] + "|" + parts[2] : stamp;
    }

    public static string Kind(Activity a) => Kind(a, DateTime.Now);

    public static string Kind(Activity a, DateTime now)
    {
        if (a == null || !(a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall) || !a.PlannedTo.HasValue)
            return NotEligible;

        if (CalendarSync.IsCustomerBooking(a)) return Booked;
        if (CalendarSync.IsOver(a, now)) return Past;

        if (HasCalendarError(a)) return Error;

        var cancelled = a.ActivityState == ActivityState.CANCEL;
        if (HasEvent(a))
        {
            if (cancelled) return CancelledInCalendar;
            return TimeOf(CalendarSync.ComputeStamp(a)) == TimeOf(a.MeetingSyncStamp) ? Sent : Changed;
        }

        if (cancelled) return NotEligible;
        return CalendarProviders.For(a) == null ? NotConnected : NotSent;
    }

    public static string Describe(Activity a)
    {
        var call = CalendarSync.IsReminderOnly(a);
        switch (Kind(a))
        {
            case NotConnected:
                var owner = ActivityUtils.SafeAssignedTo(a);
                return owner == null ? App.Translations.Calendar.StatusNoOwner : Texts.Format(App.Translations.Calendar.StatusNotConnected, owner.Name);
            case NotSent: return call ? App.Translations.Calendar.StatusNoReminder : App.Translations.Calendar.StatusNotInCalendar;
            case Sent:
                return Texts.Format(call ? App.Translations.Calendar.StatusReminderIn : App.Translations.Calendar.StatusIn,
                CalendarConnection.Name(a.MeetingProvider));
            case Changed: return call ? App.Translations.Calendar.StatusReminderChanged : App.Translations.Calendar.StatusChanged;
            case CancelledInCalendar: return App.Translations.Calendar.StatusCancelledStillIn;
            case Booked: return App.Translations.Calendar.StatusBooked;
            case Past: return App.Translations.Calendar.StatusOver;
            case Error: return Texts.Format(App.Translations.Calendar.StatusError, CalendarSync.WithoutCalendarPrefix(a.ErrorMessage));
            default: return "";
        }
    }

    public static bool CanSend(Activity a)
    {
        if (!CalendarSync.IsCalendarActivity(a)) return false;
        var kind = Kind(a);
        return (kind == NotSent || kind == Changed || kind == Error) && CalendarProviders.For(a) != null;
    }

    public static bool CanRemove(Activity a)
    {
        if (!HasEvent(a)) return false;
        var kind = Kind(a);
        return kind != Past && kind != Booked;
    }

    public static bool ShowsSendButton(Activity a)
    {
        if (!CalendarConnection.AnyProviderEnabled() || !CalendarSync.IsCalendarActivity(a)) return false;
        var kind = Kind(a);
        return kind != Sent && kind != Past && kind != Booked;
    }

    public static bool ShowsSendMeetingButton(Activity a) => ShowsSendButton(a) && !CalendarSync.IsReminderOnly(a);
    public static bool ShowsSendReminderButton(Activity a) => ShowsSendButton(a) && CalendarSync.IsReminderOnly(a);

    public static bool InvitationToSend(Activity a) => InvitationToSend(a, DateTime.Now);

    public static bool InvitationToSend(Activity a, DateTime now)
    {
        if (a == null || a.Type != ActivityType.Meeting || a.ActivityState != ActivityState.NEW) return false;
        var kind = Kind(a, now);
        if (kind == Changed || kind == Error) return true;
        if (kind != NotSent && kind != NotConnected) return false;

        if (!string.IsNullOrWhiteSpace(a.MeetingCalendarId) || NextMeetingDate.PlanIsStillAutomatic(a)) return false;
        return kind == NotSent
            || (CalendarConnection.AnyProviderEnabled() && !string.IsNullOrWhiteSpace(a.CalendarNote));
    }

    public static Guid[] InvitationsToSend(AppDatabase db, Jetveo.Runtime.Api.Data.IBusinessContext ctx)
    {
        if (db == null || ctx?.User == null)
            return ReadInvitationsToSend(db, ctx);
        var memo = InvitationsOfRequest.GetOrCreateValue(db);
        if (memo.TryGetValue(ctx.User.Id, out var hit) && DateTime.UtcNow - hit.At < TenantContext.RequestKeep)
            return hit.Ids;
        var ids = ReadInvitationsToSend(db, ctx);
        memo[ctx.User.Id] = (ids, DateTime.UtcNow);
        return ids;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<Guid, (Guid[] Ids, DateTime At)>> InvitationsOfRequest
        = new System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<Guid, (Guid[] Ids, DateTime At)>>();

    private static Guid[] ReadInvitationsToSend(AppDatabase db, Jetveo.Runtime.Api.Data.IBusinessContext ctx)
    {
        var now = DateTime.Now;
        return Scope.ActivitiesOfTenant(db.ActivitySet, db, ctx)
            .Where(a => a.Type == ActivityType.Meeting && a.ActivityState == ActivityState.NEW && a.PlannedTo.HasValue && a.PlannedTo.Value >= now)
            .ToList()
            .Where(a => InvitationToSend(a, now))
            .Select(a => a.Id)
            .ToArray();
    }

    public static string InvitationNotice(Activity a)
    {
        var kind = Kind(a);
        return kind == Changed ? App.Translations.Calendar.NoticeChanged
            : kind == NotSent ? App.Translations.Calendar.NoticeNotSent
            : kind == Error ? App.Translations.Calendar.NoticeFailed
            : Describe(a);
    }

    public static IQueryable<Activity> Candidates(IQueryable<Activity> all, AppDatabase db, Jetveo.Runtime.Api.Data.IBusinessContext ctx, bool allUsers = false)
    {
        var now = DateTime.Now;
        var q = all.Where(a => (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall)
            && a.PlannedTo.HasValue && a.PlannedTo.Value >= now
            && (a.ActivityState == null || a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI
                || (a.ActivityState == ActivityState.CANCEL && a.MeetingExternalEventId != null && a.MeetingExternalEventId != "")));

        if (!(allUsers && MaySeeOthers(db, ctx)))
            q = q.Where(a => a.AssignedTo.Account == ctx.User);

        var preferences = VisibilityScope.PreferencesOf(db, ctx);
        if (!preferences.ShowSystem)
            q = VisibilityScope.WithoutSystemSteps(q);

        return q.OrderBy(a => a.PlannedTo);
    }

    public static bool MaySeeOthers(AppDatabase db, Jetveo.Runtime.Api.Data.IBusinessContext ctx) =>
        VisibilityScope.CanSeeAllActivities(db, ctx);
}
