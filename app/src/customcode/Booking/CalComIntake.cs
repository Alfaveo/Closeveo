namespace Closeveo;

using System;
using System.Linq;

internal static class CalComIntake
{
    private const string SourceName = "Cal.com";
    private const string EventUnparsed = "unparsed";

    internal static string SourceNameOf(string eventSlug)
    {
        var slug = (eventSlug ?? "").Trim();
        return slug.Length == 0 ? SourceName : $"{SourceName} / {slug}";
    }

    internal static InquirySource SourceOf(AppDatabase db, string eventSlug)
    {
        var name = SourceNameOf(eventSlug);
        if (name == SourceName)
            return UserUtils.GetOrCreateInquirySource(db, SourceName);

        var known = TenantMatch.InquirySources(db).Any(s => s.Name == name && !s.Archived);
        var setting = UserUtils.GetOrCreateInquirySource(db, name);
        if (known)
            return setting;

        var generic = TenantMatch.InquirySources(db).Where(s => s.Name == SourceName && !s.Archived).AsEnumerable()
            .OrderByDescending(s => s.DefaultUser != null).FirstOrDefault();
        setting.DefaultUser = generic?.DefaultUser;
        setting.NotifyOwner = generic?.NotifyOwner ?? false;
        db.SaveChanges();
        App.Log.Warning($"Cal.com webhook: no inquiry source named '{name}', created it (no product, no entry step, "
            + $"default user '{setting.DefaultUser?.Name ?? "-"}'). Until it is configured, bookings of this event type "
            + "come in as plain meetings.");
        return setting;
    }

    internal static AppUser HostOf(AppDatabase db, string organizerEmail)
    {
        var email = (organizerEmail ?? "").Trim().ToLowerInvariant();
        if (email.Length == 0)
            return null;
        var candidates = TenantMatch.Users(db)
            .Where(u => (u.Email != null && u.Email.ToLower() == email)
                || (u.MicrosoftEmail != null && u.MicrosoftEmail.ToLower() == email)
                || (u.GoogleEmail != null && u.GoogleEmail.ToLower() == email))
            .ToList();
        if (candidates.Count == 0)
            return null;
        var tenant = TenantMatch.TenantOf(db);
        if (tenant == null)
            return candidates[0];
        var now = DateTime.Now;
        var eligible = new HashSet<Guid>(db.TenantMembershipSet
            .Where(m => m.Tenant == tenant && m.Active && m.User != null
                && (m.ExpiresAt == null || m.ExpiresAt > now)
                && (m.Role == TenantRole.OWNER || m.Role == TenantRole.ADMIN || m.Role == TenantRole.MEMBER))
            .Select(m => m.User.Id)
            .ToList());
        return candidates.FirstOrDefault(u => eligible.Contains(u.Id));
    }

    private static string Truncate(string text, int maxChars = 4000)
        => string.IsNullOrEmpty(text) || text.Length <= maxChars ? (text ?? "") : text.Substring(0, maxChars);

    internal static IntakePlacement.Request BuildUnparsedRequest(string rawPayload, string reason, string stamp)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? App.Translations.Intake.ReasonUnreadable : reason.Trim();
        return new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Active,
            Origin = "Cal.com webhook",
            SourceName = SourceName,
            Title = Texts.Format(App.Translations.Inquiries.UnparsedFormName, SourceName, stamp ?? ""),
            Message = Texts.Format(App.Translations.Inquiries.UnparsedRawData, SourceName) + "\n" + Truncate(rawPayload),
            UnreadableReason = why,
        };
    }

    internal static WebhookIntake.Result PlaceUnparsed(AppDatabase db, string rawPayload, string reason)
    {
        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            App.Log.Warning("Cal.com webhook: empty payload");
            return WebhookIntake.Result.Failed("Empty payload");
        }

        var fingerprint = WebhookLog.Fingerprint(rawPayload);
        if (WebhookLog.AlreadyHandled(db, WebhookLog.SourceCalCom, fingerprint, EventUnparsed))
        {
            App.Log.Warning($"Cal.com webhook: unparsed booking {fingerprint} has already been processed, skipping the retry");
            return WebhookIntake.Result.Done("Duplicate unparsed webhook");
        }

        WebhookHistory history = null;
        try
        {
            history = WebhookLog.Start(db, WebhookLog.SourceCalCom, fingerprint, EventUnparsed,
                name: $"{SourceName} unparsed booking", payload: Truncate(rawPayload));

            IntakePlacement.Result placed;
            using (Texts.For(TenantConfig.AmbientTenant(db)))
            {
                var stamp = DateTime.Now.ToString("d. M. yyyy HH:mm");
                placed = IntakePlacement.Place(db, BuildUnparsedRequest(rawPayload, reason, stamp));
            }

            var summary = $"Inquiry intake: {placed.Describe()}";
            WebhookLog.Finish(db, history, summary);
            App.Log.Warning($"Cal.com webhook: payload could not be read ({reason}) - {placed.Describe()}");
            return WebhookIntake.Result.Done(summary);
        }
        catch (Exception ex)
        {
            App.Log.Error("Cal.com webhook (unparsed)", ex);
            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            return WebhookIntake.Result.Failed("Internal error processing webhook");
        }
    }
}
