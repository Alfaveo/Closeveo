namespace Closeveo;

using System;
using System.Linq;

internal static class BookingIntake
{
    internal sealed class Request
    {
        public string Name = "";
        public string Email = "";
        public string Phone = "";

        public string CompanyName = "";

        public string CompanyWeb = "";

        public string Source = "";

        public string SourceDetail = "";

        public string Note = "";
        public InquirySource Setting;

        public AppUser Owner;

        public Product Product;
        public MeetingBookingUtils.BookingInfo Booking;

        public string Origin = "Booking";
    }

    internal sealed class Outcome
    {
        public Deal Deal;

        public Activity Activity;
        public bool NewInquiry;

        public bool Failed;

        public string Summary = "";
    }

    internal enum Filing
    {

        None,

        NewDeal,

        ExistingDeal,
    }

    internal static Filing FilingOf(IntakePlacement.Result placed)
    {
        if (placed == null)
            return Filing.None;
        switch (placed.Outcome)
        {
            case IntakePlacement.Outcome.NewInquiry:
            case IntakePlacement.Outcome.LinkedInquiry:
                return placed.Deal != null ? Filing.NewDeal : Filing.None;
            case IntakePlacement.Outcome.MessageOnDeal:
            case IntakePlacement.Outcome.ActivityOnDeal:
                return placed.Deal != null ? Filing.ExistingDeal : Filing.None;
            default:
                return Filing.None;
        }
    }

    internal static IntakePlacement.Request BuildRequest(Request r)
    {
        var booking = r.Booking;
        var email = (r.Email ?? "").Trim();
        var name = (r.Name ?? "").Trim();
        return new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Active,
            Origin = string.IsNullOrWhiteSpace(r.Origin) ? "Booking" : r.Origin,
            Source = r.Setting,
            SourceName = r.Setting?.Name ?? r.Source ?? "",
            SourceDetail = r.SourceDetail ?? "",

            Name = name.Contains('@') ? "" : name,
            Email = email,
            Phone = r.Phone ?? "",
            CompanyName = r.CompanyName ?? "",

            CompanyWeb = string.IsNullOrWhiteSpace(r.CompanyWeb) ? InquiryUtils.CompanyWebFromEmail(email) : r.CompanyWeb.Trim(),
            Subject = booking?.EventTitle ?? "",
            Message = r.Note ?? "",
            Owner = r.Owner,
            Product = r.Product,
            MeetingStart = booking?.Start,
            MeetingEnd = booking?.End,
            CalendarUid = booking?.Uid ?? "",
            OnlineUrl = SafeOnlineUrl(booking?.OnlineUrl),
            MessageNote = false,
        };
    }

    internal static string SafeOnlineUrl(string url)
    {
        var trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0)
            return "";
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? trimmed : "";
    }

    internal static string FormatResult(IntakePlacement.Result placed, Activity meeting)
    {
        var description = placed?.Describe() ?? "";
        return meeting != null
            ? $"Inquiry intake: {description}, booking on '{meeting.Name}'"
            : $"Inquiry intake: {description}, no activity for the booking";
    }

    internal static Outcome Place(AppDatabase db, Request r)
    {
        var setting = r.Setting;
        var booking = r.Booking;

        var placed = IntakePlacement.Place(db, BuildRequest(r));
        var deal = placed.Deal;
        setting = setting ?? deal?.InquirySource;

        var fallback = r.Owner ?? setting?.DefaultUser ?? placed.Owner;

        Activity activity = null;
        var failed = false;
        var filing = FilingOf(placed);
        switch (filing)
        {
            case Filing.NewDeal:

                activity = BookedEntryStep(db, deal, booking)
                    ?? MeetingBookingUtils.CreateBookingOnDeal(db, deal, placed.Contact, setting, booking,
                           placed.Owner ?? deal.Owner, fallback);
                if (activity == null)
                    App.Log.Error($"{r.Origin}: booking {booking?.Uid} on the new inquiry '{deal.Name}' could not be recorded");
                break;

            case Filing.ExistingDeal:

                activity = MeetingBookingUtils.CreateBookingOnDeal(db, deal, placed.Contact, setting, booking, null, fallback);
                failed = activity == null;
                break;

            default:
                App.Log.Warning($"{r.Origin}: booking {booking?.Uid} is {placed.Outcome} ({placed.Reason}): "
                    + "no meeting in the CRM.");
                break;
        }

        if (failed)
            App.Log.Error($"{r.Origin}: booking {booking?.Uid} could not be turned into an activity (deal={deal?.Id})");

        var summary = FormatResult(placed, activity);
        App.Log.Info($"{r.Origin}: {summary}.");
        return new Outcome
        {
            Deal = deal,
            Activity = activity,
            NewInquiry = filing == Filing.NewDeal,
            Failed = failed,
            Summary = summary,
        };
    }

    private static Activity BookedEntryStep(AppDatabase db, Deal deal, MeetingBookingUtils.BookingInfo booking)
    {
        if (deal == null || booking == null)
            return null;

        var uid = (booking.Uid ?? "").Trim();
        var steps = TenantMatch.Activities(db)
            .Where(a => a.Deal == deal && a.DefaultActivity != null
                && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall)
                && a.ActivityState != ActivityState.CANCEL)
            .ToList();
        return steps.FirstOrDefault(a => uid.Length > 0 && a.MeetingCalendarId == uid && a.Type == ActivityType.Meeting)
            ?? steps.FirstOrDefault(a => uid.Length > 0 && a.MeetingCalendarId == uid)
            ?? steps.Where(a => a.PlannedTo.HasValue && Math.Abs((a.PlannedTo.Value - booking.Start).TotalSeconds) < 1)
                .OrderBy(a => a.Type == ActivityType.Meeting ? 0 : 1)
                .FirstOrDefault();
    }
}
