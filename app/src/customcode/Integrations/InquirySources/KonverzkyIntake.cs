namespace Closeveo;

using System;
using System.Text;

public static class KonverzkyIntake
{
    private const string InquirySourceName = "Konverzky-FaktApp";
    private const string EventUnparsed = "unparsed";

    public static WebhookIntake.Result Handle(AppDatabase db, string payloadJson)
    {
        ApiKonverzky.ReceivedFormWebhookDto webhook;
        try
        {
            webhook = ApiKonverzky.WebhookSerializer.Deserialize(payloadJson);
        }
        catch (Exception ex)
        {
            return PlaceUnparsedAsInquiry(db, payloadJson, ex.Message);
        }

        if (webhook == null)
        {
            App.Log.Warning("Webhook konverzka: empty payload");
            return WebhookIntake.Result.Failed("Empty payload");
        }

        App.Log.Debug("Konverzka webhook", webhook);

        if (webhook.WebhookType != "received_form")
        {
            App.Log.Warning($"Webhook konverzka: invalid type: [{webhook.WebhookType}]");
            return WebhookIntake.Result.Failed("Invalid webhook type");
        }

        if (webhook.CustomerInfo == null
            || (string.IsNullOrWhiteSpace(webhook.CustomerInfo.Name)
                && string.IsNullOrWhiteSpace(webhook.CustomerInfo.Phone)
                && string.IsNullOrWhiteSpace(webhook.CustomerInfo.Email)))
        {
            return PlaceUnparsedAsInquiry(db, payloadJson, "customer_info carries no name, e-mail or phone");
        }

        var contactPhone = PhoneUtils.ToE164(webhook.CustomerInfo.Phone);

        WebhookHistory history = null;

        try
        {

            var externalId = WebhookLog.Fingerprint(payloadJson);
            var eventType = webhook.WebhookType ?? "";

            var delivery = WebhookLog.Classify(db, WebhookLog.SourceKonverzky, externalId, eventType);

            if (delivery == WebhookLog.Delivery.InFlight)
            {

                App.Log.Warning($"Webhook konverzka [{eventType}]: submission {externalId} is still being processed by another attempt, asking for a redelivery");
                return WebhookIntake.Result.Failed("Submission is still in flight");
            }

            if (WebhookLog.ExceededAttempts(db, WebhookLog.SourceKonverzky, externalId, eventType))
            {
                App.Log.Warning($"Webhook konverzka [{eventType}]: submission {externalId} exceeded the attempt limit");
                return WebhookIntake.Result.Failed("Submission exceeded limit");
            }

            history = WebhookLog.Start(db, WebhookLog.SourceKonverzky, externalId,
                eventType: eventType,
                name: $"Konverzky {webhook.CustomerInfo.Name ?? ""}".Trim(),
                payload: payloadJson,
                reference: webhook.Project?.Name,
                participants: string.Join(", ", new[] { webhook.CustomerInfo.Email, contactPhone }
                    .Where(p => !string.IsNullOrWhiteSpace(p))));

            var note = BuildNote(webhook, contactPhone);

            var decision = InquiryIntakeGuard.EvaluateInbound(db, new InquiryIntakeGuard.Candidate
            {
                Name = webhook.CustomerInfo.Name ?? "",
                Company = webhook.CustomerInfo.Company ?? "",
                Email = webhook.CustomerInfo.Email ?? "",
                Phone = contactPhone ?? webhook.CustomerInfo.Phone ?? "",
                Message = note,
                Source = WebhookLog.SourceKonverzky,
            }, allowAiTriage: true);

            return PlaceAsInquiry(db, webhook, contactPhone, note, decision, history);
        }
        catch (Exception ex)
        {
            App.Log.Error("Konverzka webhook", ex);

            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            return WebhookIntake.Result.Failed(ex.Message);
        }
    }

    private static WebhookIntake.Result PlaceAsInquiry(AppDatabase db, ApiKonverzky.ReceivedFormWebhookDto webhook,
        string contactPhone, string note, InquiryIntakeGuard.Decision decision, WebhookHistory history)
    {
        var setting = UserUtils.GetOrCreateInquirySource(db, InquirySourceName);
        var placed = IntakePlacement.Place(db, BuildRequest(webhook, contactPhone, note, decision, setting));
        var summary = FormatResult(placed, decision);
        WebhookLog.Finish(db, history, summary, placed.Activity);
        return WebhookIntake.Result.Done(summary);
    }

    private static WebhookIntake.Result PlaceUnparsedAsInquiry(AppDatabase db, string rawPayload, string reason)
    {
        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            App.Log.Warning("Webhook konverzka: empty payload");
            return WebhookIntake.Result.Failed("Empty payload");
        }

        var fingerprint = WebhookLog.Fingerprint(rawPayload);
        if (WebhookLog.AlreadyHandled(db, WebhookLog.SourceKonverzky, fingerprint, EventUnparsed))
        {
            App.Log.Warning($"Webhook konverzka: unparsed submission {fingerprint} has already been processed, skipping the retry");
            return WebhookIntake.Result.Done("Duplicate unparsed webhook");
        }

        WebhookHistory history = null;
        try
        {
            history = WebhookLog.Start(db, WebhookLog.SourceKonverzky, fingerprint, EventUnparsed,
                name: $"{WebhookLog.SourceKonverzky} unparsed submission", payload: rawPayload);

            IntakePlacement.Result placed;
            using (Texts.For(TenantConfig.AmbientTenant(db)))
            {
                var stamp = DateTime.Now.ToString("d. M. yyyy HH:mm");
                placed = IntakePlacement.Place(db, BuildUnparsedRequest(rawPayload, reason, stamp));
            }

            var summary = FormatResult(placed, null);
            WebhookLog.Finish(db, history, summary);
            App.Log.Warning($"Webhook konverzka: payload could not be parsed ({reason}) - {placed.Describe()}");
            return WebhookIntake.Result.Done(summary);
        }
        catch (Exception ex)
        {
            App.Log.Error("Konverzka webhook (unparsed)", ex);
            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            return WebhookIntake.Result.Failed(ex.Message);
        }
    }

    internal static string ResolveFullName(ApiKonverzky.CustomerInfoDto info)
    {
        if (info == null)
            return "";
        if (!string.IsNullOrWhiteSpace(info.Name))
            return info.Name.Trim();
        return string.Join(" ", new[] { info.FirstName, info.LastName }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim()));
    }

    internal static string BuildSourceDetail(ApiKonverzky.ReceivedFormWebhookDto webhook)
    {
        if (webhook == null)
            return "";

        var pageOrProject = !string.IsNullOrWhiteSpace(webhook.Page?.Name)
            ? webhook.Page.Name.Trim()
            : (webhook.Project?.Name ?? "").Trim();

        var parts = new[] { webhook.UTM?.Source, webhook.UTM?.Campaign, pageOrProject }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return string.Join(" / ", parts);
    }

    internal static IntakePlacement.Request BuildRequest(ApiKonverzky.ReceivedFormWebhookDto webhook,
        string contactPhone, string note, InquiryIntakeGuard.Decision decision, InquirySource setting)
    {
        var info = webhook?.CustomerInfo;
        var subject = !string.IsNullOrWhiteSpace(webhook?.Page?.Name)
            ? webhook.Page.Name.Trim()
            : (!string.IsNullOrWhiteSpace(webhook?.Project?.Name)
                ? webhook.Project.Name.Trim()
                : (webhook?.UTM?.Campaign ?? "").Trim());

        return new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Active,
            Origin = WebhookLog.SourceKonverzky,
            Source = setting,
            SourceName = setting?.Name ?? InquirySourceName,
            SourceDetail = BuildSourceDetail(webhook),
            Name = ResolveFullName(info),
            Email = info?.Email ?? "",
            Phone = contactPhone ?? info?.Phone ?? "",
            CompanyName = (info?.Company ?? "").Trim(),

            CompanyWeb = InquiryUtils.CompanyWebFromEmail(info?.Email),
            Subject = subject,
            Message = note ?? "",
            Guard = decision,
        };
    }

    internal static IntakePlacement.Request BuildUnparsedRequest(string rawPayload, string reason, string stamp)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? App.Translations.Intake.ReasonUnreadable : reason.Trim();
        return new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Active,
            Origin = WebhookLog.SourceKonverzky,
            SourceName = InquirySourceName,
            Title = Texts.Format(App.Translations.Inquiries.UnparsedFormName, WebhookLog.SourceKonverzky, stamp ?? ""),
            Message = Texts.Format(App.Translations.Inquiries.UnparsedRawData, WebhookLog.SourceKonverzky) + "\n" + (rawPayload ?? ""),
            UnreadableReason = why,
        };
    }

    internal static string FormatResult(IntakePlacement.Result placed, InquiryIntakeGuard.Decision decision)
    {
        var description = placed?.Describe() ?? "";
        if (placed != null && placed.Outcome == IntakePlacement.Outcome.Rejected && decision != null)
            return $"Rejected ({decision.Explain()}): {description}";
        return $"Inquiry intake: {description}";
    }

    internal static string BuildNote(ApiKonverzky.ReceivedFormWebhookDto webhook, string contactPhone)
    {
        var sb = new StringBuilder();
        void Add(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            var l = (label ?? "").Trim();
            sb.AppendLine(l.Length == 0 ? value.Trim() : $"{l}: {value.Trim()}");
        }

        if (webhook.Survey != null)
        {
            foreach (var survey in webhook.Survey)
                Add(survey.Question, survey.Answer);
        }

        if (webhook.FormDataNamed != null && webhook.FormDataNamed.Count > 0)
        {
            foreach (var field in webhook.FormDataNamed)
                Add(field.Key, field.Value);
        }
        else if (webhook.FormData != null)
        {
            foreach (var field in webhook.FormData)
                Add(string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label,
                    string.IsNullOrWhiteSpace(field.Value) ? field.Url : field.Value);
        }

        Add("Page", string.IsNullOrWhiteSpace(webhook.Page?.Uri) ? webhook.Page?.Name : webhook.Page?.Uri);
        Add("UTM source", webhook.UTM?.Source);
        Add("UTM medium", webhook.UTM?.Medium);
        Add("UTM campaign", webhook.UTM?.Campaign);

        var note = sb.ToString();

        if (string.IsNullOrWhiteSpace(note))
        {
            Add("Name", webhook.CustomerInfo.Name);
            Add("E-mail", webhook.CustomerInfo.Email);
            Add("Phone", contactPhone);
            note = sb.ToString();
        }

        return note;
    }
}
