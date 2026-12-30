namespace Closeveo;

using System;
using System.Text;

public static class MetaLeadIntake
{
    private const string WebhookSource = "Meta";
    private const string EventLead = "lead";
    private const string EventUnparsed = "unparsed";

    public static WebhookIntake.Result Handle(AppDatabase db, string payloadJson)
    {
        ApiMeta.MetaLeadDto webhook;
        try
        {
            webhook = ApiMeta.WebhookSerializer.Deserialize(payloadJson);
        }
        catch (Exception ex)
        {
            return PlaceUnparsedAsInquiry(db, payloadJson, ex.Message);
        }

        if (webhook == null)
        {
            App.Log.Warning("Meta lead webhook: empty payload");
            return WebhookIntake.Result.Failed("Empty payload");
        }

        App.Log.Debug("Meta lead webhook", webhook);

        if (string.IsNullOrWhiteSpace(webhook.FullName)
            && string.IsNullOrWhiteSpace(webhook.Email)
            && string.IsNullOrWhiteSpace(webhook.Phone))
        {
            return PlaceUnparsedAsInquiry(db, payloadJson, "lead carries no name, e-mail or phone");
        }

        WebhookHistory history = null;

        try
        {

            var externalId = (webhook.LeadId ?? "").Trim();

            if (externalId != "")
            {
                var delivery = WebhookLog.Classify(db, WebhookSource, externalId, EventLead);

                if (delivery == WebhookLog.Delivery.Handled)
                {
                    App.Log.Warning($"Meta lead webhook: lead {externalId} has already been processed, skipping the duplicate");
                    return WebhookIntake.Result.Done("Duplicate webhook");
                }

                if (delivery == WebhookLog.Delivery.InFlight)
                {

                    App.Log.Warning($"Meta lead webhook: lead {externalId} is still being processed by another attempt, asking for a redelivery");
                    return WebhookIntake.Result.Failed("Lead is still in flight");
                }

                if (WebhookLog.ExceededAttempts(db, WebhookSource, externalId, EventLead))
                {
                    App.Log.Warning($"Meta lead webhook: lead {externalId} exceeded the attempt limit");
                    return WebhookIntake.Result.Failed("Lead exceeded limit");
                }
            }

            var country = (webhook.Country ?? "").Trim().ToUpperInvariant();
            var note = BuildNote(webhook, country);
            var source = BuildSourceLabel(webhook);

            history = WebhookLog.Start(db, WebhookSource, externalId, EventLead,
                name: $"Meta {webhook.FullName ?? ""}".Trim(),
                payload: payloadJson,
                reference: webhook.CampaignName,
                participants: string.Join(", ", new[] { webhook.Email, webhook.Phone }
                    .Where(p => !string.IsNullOrWhiteSpace(p))));

            var decision = InquiryIntakeGuard.EvaluateInbound(db, new InquiryIntakeGuard.Candidate
            {
                Name = webhook.FullName ?? "",
                Email = webhook.Email ?? "",
                Phone = webhook.Phone ?? "",
                Message = note,
                Source = source,
            });

            return PlaceAsInquiry(db, webhook, country, note, decision, history);
        }
        catch (Exception ex)
        {
            App.Log.Error("Meta lead webhook", ex);

            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            return WebhookIntake.Result.Failed(ex.Message);
        }
    }

    private static InquirySource ResolveSetting(AppDatabase db, string country)
    {
        var countrySettingName = $"Meta / {country}";

        return country != "" && TenantMatch.InquirySources(db).Any(s => s.Name == countrySettingName && !s.Archived)
            ? UserUtils.GetOrCreateInquirySource(db, countrySettingName)
            : UserUtils.GetOrCreateInquirySource(db, WebhookSource);
    }

    private static WebhookIntake.Result PlaceAsInquiry(AppDatabase db, ApiMeta.MetaLeadDto webhook, string country,
        string note, InquiryIntakeGuard.Decision decision, WebhookHistory history)
    {
        var setting = ResolveSetting(db, country);
        var placed = IntakePlacement.Place(db, BuildRequest(webhook, note, decision, setting));
        var summary = FormatResult(placed, decision);
        WebhookLog.Finish(db, history, summary, placed.Activity);
        return WebhookIntake.Result.Done(summary);
    }

    private static WebhookIntake.Result PlaceUnparsedAsInquiry(AppDatabase db, string rawPayload, string reason)
    {
        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            App.Log.Warning("Meta lead webhook: empty payload");
            return WebhookIntake.Result.Failed("Empty payload");
        }

        var fingerprint = WebhookLog.Fingerprint(rawPayload);
        if (WebhookLog.AlreadyHandled(db, WebhookSource, fingerprint, EventUnparsed))
        {
            App.Log.Warning($"Meta lead webhook: unparsed submission {fingerprint} has already been processed, skipping the retry");
            return WebhookIntake.Result.Done("Duplicate unparsed webhook");
        }

        WebhookHistory history = null;
        try
        {
            history = WebhookLog.Start(db, WebhookSource, fingerprint, EventUnparsed,
                name: $"{WebhookSource} unparsed submission", payload: rawPayload);

            IntakePlacement.Result placed;
            using (Texts.For(TenantConfig.AmbientTenant(db)))
            {
                var stamp = DateTime.Now.ToString("d. M. yyyy HH:mm");
                placed = IntakePlacement.Place(db, BuildUnparsedRequest(rawPayload, reason, stamp));
            }

            var summary = FormatResult(placed, null);
            WebhookLog.Finish(db, history, summary);
            App.Log.Warning($"Meta lead webhook: payload could not be parsed ({reason}) - {placed.Describe()}");
            return WebhookIntake.Result.Done(summary);
        }
        catch (Exception ex)
        {
            App.Log.Error("Meta lead webhook (unparsed)", ex);
            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            return WebhookIntake.Result.Failed(ex.Message);
        }
    }

    internal static string BuildSourceLabel(ApiMeta.MetaLeadDto webhook)
        => string.Join(" / ", new[] { "Meta lead ads", webhook?.Platform, webhook?.CampaignName }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim()));

    internal static string BuildSourceDetail(ApiMeta.MetaLeadDto webhook)
    {
        if (webhook == null)
            return "";

        var parts = new[] { webhook.CampaignName, webhook.FormName }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (parts.Length > 0)
            return string.Join(" / ", parts);

        return (webhook.Platform ?? "").Trim();
    }

    internal static IntakePlacement.Request BuildRequest(ApiMeta.MetaLeadDto webhook, string note,
        InquiryIntakeGuard.Decision decision, InquirySource setting)
    {
        webhook ??= new ApiMeta.MetaLeadDto();
        var subject = !string.IsNullOrWhiteSpace(webhook.CampaignName)
            ? webhook.CampaignName.Trim()
            : (webhook.FormName ?? "").Trim();

        return new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Active,
            Origin = WebhookSource,
            Source = setting,
            SourceName = setting?.Name ?? WebhookSource,
            SourceDetail = BuildSourceDetail(webhook),
            Name = webhook.FullName ?? "",
            Email = webhook.Email ?? "",
            Phone = webhook.Phone ?? "",

            CompanyWeb = InquiryUtils.CompanyWebFromEmail(webhook.Email),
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
            Origin = WebhookSource,
            SourceName = WebhookSource,
            Title = Texts.Format(App.Translations.Inquiries.UnparsedFormName, WebhookSource, stamp ?? ""),
            Message = Texts.Format(App.Translations.Inquiries.UnparsedRawData, WebhookSource) + "\n" + (rawPayload ?? ""),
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

    internal static string BuildNote(ApiMeta.MetaLeadDto webhook, string country)
    {
        var sb = new StringBuilder();
        void Add(string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                sb.AppendLine($"{label}: {value.Trim()}");
        }

        var platform = string.IsNullOrWhiteSpace(webhook.Platform) ? "" : $" ({webhook.Platform.Trim()})";
        Add("Source", $"{webhook.Source ?? "meta_lead_ads"}{platform}{(country == "" ? "" : " / " + country)}");
        Add("Meta lead ID", webhook.LeadId);

        Add("Created at source", DateTimeOffset.TryParse(webhook.CreatedAt, out var createdAt)
            ? createdAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
            : webhook.CreatedAt);
        Add("Company size", webhook.CompanySize);
        Add("Role", webhook.Role);
        Add("Business area", webhook.BusinessActivity);
        Add("Campaign", webhook.CampaignName);
        Add("Adset", webhook.AdsetName);
        Add("Ad", webhook.AdName);
        Add("Form", webhook.FormName);

        if (webhook.Extra != null)
        {
            foreach (var pair in webhook.Extra)
                Add(pair.Key, FlattenJson(pair.Value));
        }

        return sb.ToString();
    }

    private static string FlattenJson(System.Text.Json.JsonElement value)
    {
        switch (value.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                return value.GetString();
            case System.Text.Json.JsonValueKind.Null:
            case System.Text.Json.JsonValueKind.Undefined:
                return "";
            case System.Text.Json.JsonValueKind.Array:
                return string.Join(", ", value.EnumerateArray().Select(FlattenJson).Where(v => !string.IsNullOrWhiteSpace(v)));
            default:
                return value.GetRawText();
        }
    }
}
