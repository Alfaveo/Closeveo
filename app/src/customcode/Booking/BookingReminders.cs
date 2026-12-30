namespace Closeveo;

using System;
using System.Linq;
using System.Net;

public static class BookingReminders
{
    public const int WindowMinHours = 20;
    public const int WindowMaxHours = 26;

    public static string SendDue24h(AppDatabase db, DateTime? nowUtc = null)
    {
        if (db == null)
            return "no database";

        var now = nowUtc ?? DateTime.UtcNow;
        var from = now.AddHours(WindowMinHours);
        var to = now.AddHours(WindowMaxHours);

        var due = db.BookingSet
            .Where(b => b.Status == BookingStatus.CONFIRMED
                     && b.Reminder24hSentAt == null
                     && b.StartUtc >= from
                     && b.StartUtc <= to)
            .ToList();

        var sent = 0;
        foreach (var booking in due)
        {
            var meetingType = booking.MeetingType;
            if (meetingType == null || !meetingType.SendReminder24h)
                continue;
            if (string.IsNullOrWhiteSpace(booking.VisitorEmail))
                continue;

            var tenant = booking.Tenant ?? meetingType.Tenant ?? booking.Product?.Tenant;
            string tenantLang;
            using (Texts.For(tenant))
                tenantLang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var lang = (!string.IsNullOrWhiteSpace(booking.Language) ? booking.Language
                : !string.IsNullOrWhiteSpace(meetingType.Language) ? meetingType.Language
                : tenantLang ?? "cs").Trim().ToLowerInvariant();

            var localStart = ToVisitorTime(booking.StartUtc, booking.VisitorTimeZone);
            var whenText = localStart.ToString("d. M. yyyy HH:mm");
            var title = meetingType.Name ?? "Meeting";
            var hostName = booking.Owner?.Name ?? "";

            var subject = $"Reminder: {title} tomorrow ({whenText})";

            var name = string.IsNullOrWhiteSpace(booking.VisitorName) ? "" : WebUtility.HtmlEncode(booking.VisitorName.Trim());

            var linkHtml = string.IsNullOrWhiteSpace(booking.OnlineUrl)
                ? ""
                : $"<p><strong>Online meeting link:</strong> <a href=\"{WebUtility.HtmlEncode(booking.OnlineUrl)}\">{WebUtility.HtmlEncode(booking.OnlineUrl)}</a></p>";

            var body = $"<p>Hello{(name.Length == 0 ? "" : " " + name)},</p><p>Just a quick reminder of our meeting <strong>{WebUtility.HtmlEncode(title)}</strong> scheduled for <strong>{WebUtility.HtmlEncode(whenText)}</strong>{(string.IsNullOrWhiteSpace(hostName) ? "" : $" with {WebUtility.HtmlEncode(hostName)}")}.</p>{linkHtml}<p>If anything comes up and you need to reschedule, just reply to this e-mail.</p>";

            try
            {
                using var run = tenant != null ? TenantRun.Enter(tenant) : null;
                MailQueueUtils.EnqueueNotification(db, booking.VisitorEmail, subject, body);
                booking.Reminder24hSentAt = now;
                sent++;
            }
            catch (Exception ex)
            {
                App.Log.Warning($"BookingReminders: failed to queue 24h reminder for booking {booking.Id} ({ex.Message}).");
            }
        }

        if (sent > 0)
            db.SaveChangesWithoutEventPropagation();

        return sent == 0 ? "no 24h booking reminders due" : $"queued {sent} 24h booking reminder(s)";
    }

    internal static DateTime ToVisitorTime(DateTime utc, string tzId)
    {
        var asUtc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        if (!string.IsNullOrWhiteSpace(tzId))
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(tzId.Trim());
                return TimeZoneInfo.ConvertTimeFromUtc(asUtc, tz);
            }
            catch
            {

            }
        }
        return asUtc.ToLocalTime();
    }
}
