namespace Closeveo;

using System;
using System.Linq;

internal static class MeetingBookingUtils
{

    internal sealed class BookingInfo
    {
        public DateTime Start;
        public DateTime End;
        public string Uid;
        public string OnlineUrl;
        public string EventTitle;

        public string Note;

        public string Heading;

        public decimal DurationMinutes => (decimal)(End - Start).TotalMinutes;
    }

    private const string BlockSeparator = "<hr style=\"display:inline-block;width:98%\">";

    internal static Activity CreateBookingOnDeal(AppDatabase db, Deal deal, Contact contact, InquirySource setting,
        BookingInfo booking, AppUser owner, AppUser fallbackOwner)
    {
        if (booking == null || deal == null)
            return null;

        contact = contact ?? deal.Contact;

        if (HasMeeting(db, deal))
            return RecordHiddenBooking(db, deal, contact, booking, null);

        var template = InquiryUtils.EntryTemplatesOf(setting)
            .FirstOrDefault(t => t.Type == ActivityType.Meeting || t.Type == ActivityType.PhoneCall);

        var assignee = template?.DefaultAssignmentTo
            ?? owner
            ?? TenantMatch.Activities(db)
                .Where(a => a.Deal == deal && a.AssignedTo != null)
                .OrderByDescending(a => a.DateCreated)
                .Select(a => a.AssignedTo)
                .FirstOrDefault()
            ?? deal.Owner
            ?? setting?.DefaultUser
            ?? fallbackOwner;

        if (assignee == null)
        {

            App.Log.Error($"MeetingBookingUtils: booking {booking.Uid} on {Describe(deal)} has nobody to assign to "
                + "(no template assignee, no activity owner, no deal owner, no default user of the source) - no activity created.");
            return null;
        }

        return AddBookingMeeting(db, deal, contact, booking, template, assignee);
    }

    private static Activity AddBookingMeeting(AppDatabase db, Deal deal, Contact contact, BookingInfo booking,
        DefaultActivity template, AppUser owner)
    {

        using var language = Language(db, deal);
        var eventTitle = string.IsNullOrWhiteSpace(booking.EventTitle) ? App.Translations.Booking.BookedMeeting : booking.EventTitle.Trim();
        var baseName = string.IsNullOrWhiteSpace(template?.Name) ? eventTitle : template.Name;

        var activity = new Activity
        {
            Name = ActivityUtils.ComposeActivityName(baseName, deal, contact),

            Description = template?.Description ?? "",
            Type = template?.Type ?? ActivityType.Meeting,
            AssignedTo = owner,
            Deal = deal,
            Contact = contact,
            DefaultActivity = template,
        };
        if (deal.Tenant != null)
            activity.Tenant = deal.Tenant;

        AiOwnership.ApplyBirthState(db, activity, template);

        ApplyBookingFields(activity, booking);
        AppendBookingBlock(activity, booking, (booking.Heading ?? App.Translations.Booking.FromCalcom));

        db.ActivitySet.Add(activity);

        ProductFamilyUtils.SeedFromDeal(db, activity);
        db.SaveChanges();

        App.Log.Info($"MeetingBookingUtils: booking {booking.Uid} created activity '{activity.Name}' "
            + $"on {Describe(deal)} ({booking.Start:g}-{booking.End:t}, template "
            + $"'{template?.Name ?? "-"}', product '{activity.Product?.Name ?? "-"}', owner {owner.Name}).");
        return activity;
    }

    internal static Activity OpenChainStepOf(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return null;

        return db.ActivitySet
            .Where(a => a.Deal == deal && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall)
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .AsEnumerable()
            .Where(a => a.PreviousActivity != null)
            .OrderByDescending(a => a.DateCreated)
            .FirstOrDefault();
    }

    internal static Activity FindUnclaimedBooking(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return null;

        var now = DateTime.Now;

        var candidates = db.ActivitySet
            .Where(a => a.Deal == deal && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Note)
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                && a.PlannedTo.HasValue && a.PlannedTo.Value > now)
            .AsEnumerable()
            .Where(a => a?.PreviousActivity == null
                && (IsHiddenBooking(a)
                    || (a.Type != ActivityType.Note
                        && a.MeetingProvider == ActivityMeetingProvider.Other
                        && !string.IsNullOrWhiteSpace(a.MeetingCalendarId))))
            .ToArray();

        if (candidates.Length == 1)
            return candidates[0];

        if (candidates.Length > 1)
        {
            App.Log.Warning($"MeetingBookingUtils: {candidates.Length} unclaimed bookings on "
                + $"{Describe(deal)} - none is adopted, ambiguity is not guessed.");
        }
        return null;
    }

    internal static Activity FindDecidedStepAwaitingBooking(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return null;

        var now = DateTime.Now;

        var decided = db.ActivitySet
            .Where(a => a.Deal == deal && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall)
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .AsEnumerable()
            .Where(a => a.PreviousActivity != null
                && (a.PreviousActivity.ActivityState == ActivityState.NEXT
                    || a.PreviousActivity.ActivityState == ActivityState.STAY)
                && (NextMeetingDate.PlanIsStillAutomatic(a) || (a.PlannedTo.HasValue && a.PlannedTo.Value > now))
                && string.IsNullOrWhiteSpace(a.VoipCallId)
                && string.IsNullOrWhiteSpace(a.MeetingId))
            .ToArray();

        var free = decided
            .Where(a => (string.IsNullOrWhiteSpace(a.MeetingCalendarId)
                    && string.IsNullOrWhiteSpace(a.MeetingExternalEventId))
                || IsOwnCallReminder(a))
            .ToArray();

        if (free.Length == 1)
            return free[0];

        if (free.Length > 1)
            App.Log.Warning($"MeetingBookingUtils: {free.Length} decided steps wait for a booking on "
                + $"{Describe(deal)} ({string.Join(", ", free.Select(a => $"'{a.Name}'"))}) - the booking "
                + "is parked, ambiguity is not guessed.");
        else if (decided.Length > 0)
            App.Log.Info($"MeetingBookingUtils: decided step(s) on {Describe(deal)} already carry a booking "
                + $"or a calendar event ({string.Join(", ", decided.Select(a => $"'{a.Name}'"))}) - the booking is parked.");
        return null;
    }

    internal static bool IsOwnCallReminder(Activity a) =>
        a != null && a.Type == ActivityType.PhoneCall && !CalendarSync.IsCustomerBooking(a)
        && !string.IsNullOrWhiteSpace(a.MeetingExternalEventId);

    private static void DropOwnReminder(AppDatabase db, Activity step)
    {
        var removed = CalendarSync.Unpush(db, step);
        if (removed.Success)
            return;

        App.Log.Warning($"MeetingBookingUtils: the calendar reminder of '{step.Name}' could not be removed ({removed.Message}); "
            + "the booking takes the step over anyway and the reminder stays in the calendar.");
        step.MeetingExternalEventId = "";
        step.MeetingCalendarId = "";
        step.MeetingSyncStamp = "";
    }

    internal static bool AdoptBookingInto(AppDatabase db, Activity followUp, Activity booking)
    {
        if (followUp == null || booking == null || followUp == booking)
            return false;

        followUp.PlannedTo = booking.PlannedTo;
        followUp.PlannedEnd = booking.PlannedEnd;
        followUp.Duration = booking.Duration;
        followUp.MeetingCalendarId = booking.MeetingCalendarId;
        followUp.MeetingOnlineUrl = booking.MeetingOnlineUrl;
        followUp.MeetingProvider = booking.MeetingProvider;
        if (!string.IsNullOrWhiteSpace(booking.MeetingExternalEventId))
        {
            followUp.MeetingExternalEventId = booking.MeetingExternalEventId;
            followUp.MeetingOwner = booking.MeetingOwner;
            followUp.MeetingSyncStamp = booking.MeetingSyncStamp;
        }

        var hidden = IsHiddenBooking(booking);

        booking.MeetingCalendarId = "";
        booking.MeetingExternalEventId = "";
        booking.MeetingSyncStamp = "";

        var takenOver = Texts.In(followUp.Tenant ?? followUp.Deal?.Tenant, () => App.Translations.Booking.TakenOverBy);
        var note = $"{BlockSeparator}<p>{Texts.Format(takenOver, System.Net.WebUtility.HtmlEncode(followUp.Name ?? ""))}</p>";
        if (hidden)
        {
            booking.PreviousActivity = followUp;
            booking.Description = $"{booking.Description}{note}";

            if (booking.CanChangeState(ActivityState.CLOSE))
                booking.ActivityState = ActivityState.CLOSE;
        }
        else
        {
            if (booking.CanChangeState(ActivityState.CANCEL))
                booking.ActivityState = ActivityState.CANCEL;
            booking.StepVisibility = StepVisibility.SYSTEM;
            booking.Description = $"{booking.Description}{note}";
        }

        App.Log.Info($"MeetingBookingUtils: step '{followUp.Name}' took over the booking from "
            + $"'{booking.Name}' ({followUp.PlannedTo:g}, uid {followUp.MeetingCalendarId}"
            + $"{(string.IsNullOrWhiteSpace(followUp.MeetingExternalEventId) ? "" : ", Outlook event")}).");
        return true;
    }

    internal static bool IsHiddenBooking(Activity a) =>
        a != null
        && a.Type == ActivityType.Note
        && a.StepVisibility == StepVisibility.SYSTEM
        && (!string.IsNullOrWhiteSpace(a.MeetingCalendarId) || !string.IsNullOrWhiteSpace(a.MeetingExternalEventId));

    internal static DateTime FallbackCheckAt(DateTime bookedStart)
    {
        var now = DateTime.Now;
        var due = bookedStart.AddHours(-2);
        if (due > now.AddHours(24)) due = now.AddHours(24);
        if (due < now.AddMinutes(15)) due = now.AddMinutes(15);
        return due;
    }

    internal static Activity RecordHiddenBooking(AppDatabase db, Deal deal, Contact contact, AppUser owner,
        string title, DateTime start, DateTime? end, string blockHtml, Action<Activity> identity, string origin)
    {
        if (deal == null)
            return null;

        owner = owner
            ?? db.ActivitySet
                .Where(a => a.Deal == deal && a.AssignedTo != null)
                .OrderByDescending(a => a.DateCreated)
                .Select(a => a.AssignedTo)
                .FirstOrDefault()
            ?? deal.Owner;
        if (owner == null)
        {
            App.Log.Error($"MeetingBookingUtils: {origin} booking '{title}' on deal '{deal.Name}' has nobody to "
                + "assign to (no activity owner, no deal owner) - no record created.");
            return null;
        }

        contact = contact ?? deal.Contact;
        using var language = Language(db, deal);
        var eventTitle = string.IsNullOrWhiteSpace(title) ? App.Translations.Booking.BookedMeeting : title.Trim();

        var note = new Activity
        {
            Type = ActivityType.Note,
            Name = ActivityUtils.ComposeActivityName(Texts.Format(App.Translations.Booking.Name, eventTitle), deal, contact),
            AssignedTo = owner,
            Deal = deal,
            Contact = contact,
            PlannedTo = start,
            PlannedEnd = end,
            StepVisibility = StepVisibility.SYSTEM,
            Description = blockHtml ?? "",
        };
        if (end.HasValue)
            note.Duration = (decimal)(end.Value - start).TotalMinutes;
        note.ActivityState = ActivityState.NEW;
        identity?.Invoke(note);

        var tenant = deal.Tenant ?? TenantMatch.TenantOf(db);
        if (tenant != null)
            note.Tenant = tenant;
        ProductFamilyUtils.SeedFromDeal(db, note);

        db.ActivitySet.Add(note);

        db.SaveChangesWithoutEventPropagation();

        var noteId = note.Id;
        note = db.ActivitySet.FirstOrDefault(a => a.Id == noteId) ?? note;

        var step = FindDecidedStepAwaitingBooking(db, deal);
        if (step != null && IsOwnCallReminder(step))
            DropOwnReminder(db, step);
        if (step != null && AdoptBookingInto(db, step, note))
        {

            step.AutoScheduled = false;

            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"MeetingBookingUtils: {origin} booking '{eventTitle}' on deal '{deal.Name}' went onto the "
                + $"decided step '{step.Name}' ({start:g}).");
            return step;
        }

        EngineQueue.ScheduleCommand(db, EngineQueue.CmdBookingFallback, "{}", FallbackCheckAt(start), note,
            Texts.Format(App.Translations.Booking.HiddenBookingDetail, origin, $"{start:dd.MM. HH:mm}"));
        App.Log.Info($"MeetingBookingUtils: {origin} booking '{eventTitle}' on deal '{deal.Name}' recorded as hidden "
            + $"note {note.Id} ({start:g}); the step the rep's decision creates takes it over, checked at "
            + $"{FallbackCheckAt(start):g}.");
        return note;
    }

    internal static Activity RecordHiddenBooking(AppDatabase db, Deal deal, Contact contact,
        BookingInfo booking, AppUser owner)
    {
        if (booking == null)
            return null;

        var block = "";
        if (!string.IsNullOrWhiteSpace(booking.Note))
            block = "<p><strong>" + System.Net.WebUtility.HtmlEncode(Texts.In(deal?.Tenant, () => (booking.Heading ?? App.Translations.Booking.FromCalcom)))
                + "</strong><br>" + System.Net.WebUtility.HtmlEncode(booking.Note).Replace("\n", "<br>") + "</p>";

        return RecordHiddenBooking(db, deal, contact, owner, booking.EventTitle, booking.Start, booking.End,
            block, a => ApplyBookingFields(a, booking), "cal.com");
    }

    internal static string PromoteUnclaimedBooking(AppDatabase db, Activity note)
    {
        if (note == null)
            return App.Translations.Booking.BookingGone;
        if (!IsHiddenBooking(note) || note.ActivityState != ActivityState.NEW || note.PreviousActivity != null)
            return Texts.Format(App.Translations.Booking.BookingTakenOver, note.Name);

        Activity waitingOn = null;
        try { waitingOn = OpenChainStepOf(db, note.Deal); }
        catch (Exception) {   }

        note.Type = ActivityType.Meeting;
        note.StepVisibility = StepVisibility.BUSINESS;
        using (Texts.For(note.Tenant ?? note.Deal?.Tenant))
            note.Description = (waitingOn == null
                    ? App.Translations.Booking.Unclaimed
                    : Texts.Format(App.Translations.Booking.UnclaimedWaiting, System.Net.WebUtility.HtmlEncode(waitingOn.Name ?? "")))
                + BlockSeparator + (note.Description ?? "");

        db.SaveChangesWithoutEventPropagation();

        App.Log.Warning($"MeetingBookingUtils: booking '{note.Name}' ({note.PlannedTo:g}) was not taken over by any "
            + "step in time - it is now a meeting of its own.");
        return Texts.Format(App.Translations.Booking.BookingBecameMeeting, note.Name);
    }

    internal static Activity FindByCalendarUid(AppDatabase db, string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return null;

        var u = uid.Trim();
        return TenantMatch.Activities(db)
            .Where(a => a.MeetingCalendarId == u && a.ActivityState != ActivityState.CANCEL)
            .AsEnumerable()
            .OrderByDescending(a => a.DateCreated)
            .FirstOrDefault();
    }

    internal static Activity ApplyCancellation(AppDatabase db, string uid, string reason)
    {
        var activity = FindByCalendarUid(db, uid);
        if (activity == null)
            return null;

        using (Texts.For(activity.Tenant ?? activity.Deal?.Tenant))
            activity.Description = $"{activity.Description}{BlockSeparator}"
                + "<p>" + Texts.Format(App.Translations.Booking.CancelledByCustomer, $"{DateTime.Now:dd.MM.yyyy HH:mm}")
                + (string.IsNullOrWhiteSpace(reason) ? "" : " " + Texts.Format(App.Translations.Booking.Reason, System.Net.WebUtility.HtmlEncode(reason)))
                + "</p>";

        if (activity.CanChangeState(ActivityState.CANCEL))
        {
            activity.ActivityState = ActivityState.CANCEL;
        }
        else
        {
            App.Log.Warning($"MeetingBookingUtils: booking {uid} was cancelled but activity "
                + $"'{activity.Name}' is in state {activity.ActivityState?.Code ?? "-"} and cannot move to "
                + "CANCEL - the note is written, the state is left alone.");
        }

        db.SaveChanges();
        App.Log.Info($"MeetingBookingUtils: booking {uid} cancelled -> activity '{activity.Name}'.");
        return activity;
    }

    internal static Activity ApplyReschedule(AppDatabase db, string previousUid, BookingInfo booking)
    {
        if (booking == null)
            return null;

        var activity = FindByCalendarUid(db, previousUid) ?? FindByCalendarUid(db, booking.Uid);
        if (activity == null)
            return null;

        var was = activity.PlannedTo;
        ApplyBookingFields(activity, booking);
        AppendBookingBlock(activity, booking,
            Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Booking.Rescheduled, $"{was:dd.MM.yyyy HH:mm}"));
        db.SaveChanges();

        App.Log.Info($"MeetingBookingUtils: booking {booking.Uid} rescheduled activity "
            + $"'{activity.Name}' from {was:g} to {booking.Start:g}-{booking.End:t}.");
        return activity;
    }

    internal static string DormantReason(DealStage dealStage, DateTime? qualifiedAt)
    {
        if (dealStage == DealStage._9LOST)
            return qualifiedAt == null
                ? App.Translations.Booking.InquiryDiscarded
                : App.Translations.Booking.DealLost;
        return null;
    }

    internal static AppUser ResolveDormantOwner(Activity activity, Deal deal, Func<AppUser, bool> isAllowed = null)
    {
        var candidates = new[] { deal?.Owner, ActivityUtils.SafeAssignedTo(activity) };
        return candidates.FirstOrDefault(u => u != null && !string.IsNullOrWhiteSpace(u.Email) && (isAllowed == null || isAllowed(u)));
    }

    private static AppUser ResolveEligibleDormantOwner(AppDatabase db, Tenant tenant, Activity activity, Deal deal)
    {
        if (db == null || tenant == null)
            return null;

        var now = DateTime.Now;
        var activeMembers = db.TenantMembershipSet
            .Where(m => m.Tenant == tenant && m.Active && (m.ExpiresAt == null || m.ExpiresAt > now)
                && m.User != null && m.Role != null && m.Role.Code != Access.RoleExternal)
            .ToList();
        var allowedIds = new HashSet<Guid>(activeMembers.Select(m => m.User.Id));

        var owner = ResolveDormantOwner(activity, deal, u => allowedIds.Contains(u.Id));
        if (owner != null)
            return owner;

        return activeMembers
            .Where(m => (m.Role.Code == Access.RoleOwner || m.Role.Code == Access.RoleAdmin) && !string.IsNullOrWhiteSpace(m.User.Email))
            .OrderBy(m => m.Role.Code == Access.RoleOwner ? 0 : 1)
            .Select(m => m.User)
            .FirstOrDefault();
    }

    internal static void NotifyInboundOnDormantDeal(AppDatabase db, Activity activity, Deal deal)
    {
        if (activity == null || deal == null)
            return;

        var tenant = deal.Tenant ?? activity.Tenant;
        using var run = tenant != null ? TenantRun.Enter(tenant) : null;
        using var language = Texts.For(tenant ?? TenantConfig.AmbientTenant(db));
        var reason = DormantReason(deal.DealStage, deal.QualifiedAt);
        if (reason == null)
            return;

        var isDiscardedInquiry = DealQualification.IsDiscardedInquiry(deal);
        var subjectName = deal.Name ?? "-";

        var owner = ResolveEligibleDormantOwner(db, tenant, activity, deal);
        if (owner == null)
        {
            App.Log.Warning($"MeetingBookingUtils: inbound '{activity.Name}' landed on a dormant "
                + $"{(isDiscardedInquiry ? "inquiry" : "deal")} '{subjectName}' ({reason}) "
                + "but there is no active tenant owner with an e-mail to tell.");
            return;
        }

        try
        {
            var title = isDiscardedInquiry
                ? App.Translations.Booking.DormantInquiryTitle
                : App.Translations.Booking.DormantDealTitle;
            var message = isDiscardedInquiry
                ? App.Translations.Booking.DormantInquiryMessage
                : App.Translations.Booking.DormantDealMessage;
            var subject = Texts.Format(
                isDiscardedInquiry
                    ? App.Translations.Booking.DormantInquirySubject
                    : App.Translations.Booking.DormantDealSubject,
                subjectName);

            var model = new TemplateObject.MainNotifyModel
            {
                Title = title,
                Message = message,
                Content = AppTemplates.Notify.NewActivity.Render(activity),
                Link = $"{App.Urls.Pages.Activity_detail.Generate(activity)}"
            };

            MailQueueUtils.EnqueueNotification(db, owner.Email, subject, AppTemplates.Notify.Main.Render(model));

            App.Log.Info($"MeetingBookingUtils: queued a note to {owner.Email} about '{activity.Name}' on "
                + $"dormant {(isDiscardedInquiry ? "inquiry" : "deal")} '{subjectName}' ({reason}).");
        }
        catch (Exception ex)
        {
            App.Log.Error($"MeetingBookingUtils: could not tell {owner.Email} about '{activity.Name}' "
                + $"on dormant {(isDiscardedInquiry ? "inquiry" : "deal")} '{subjectName}'", ex);
        }
    }

    private static void ApplyBookingFields(Activity activity, BookingInfo booking)
    {
        activity.PlannedTo = booking.Start;
        activity.PlannedEnd = booking.End;
        activity.Duration = booking.DurationMinutes;

        if (!string.IsNullOrWhiteSpace(booking.Uid))
            activity.MeetingCalendarId = booking.Uid;
        if (!string.IsNullOrWhiteSpace(booking.OnlineUrl))
            activity.MeetingOnlineUrl = booking.OnlineUrl;

        activity.MeetingProvider = ActivityMeetingProvider.Other;
    }

    private static void AppendBookingBlock(Activity activity, BookingInfo booking, string heading)
    {
        if (booking == null || string.IsNullOrWhiteSpace(booking.Note))
            return;

        var body = System.Net.WebUtility.HtmlEncode(booking.Note).Replace("\n", "<br>");
        activity.Description = $"{activity.Description}{BlockSeparator}"
            + $"<p><strong>{System.Net.WebUtility.HtmlEncode(heading)}</strong><br>{body}</p>";
    }

    internal static bool HasMeeting(AppDatabase db, Deal deal) =>
        deal != null
        && db.ActivitySet.Any(a => a.Deal == deal && a.Type == ActivityType.Meeting && a.ActivityState != ActivityState.CANCEL);

    private static string Describe(Deal deal) => $"deal '{deal?.Name ?? "-"}'";

    private static IDisposable Language(AppDatabase db, Deal deal) =>
        Texts.For(deal?.Tenant ?? TenantConfig.AmbientTenant(db));
}
