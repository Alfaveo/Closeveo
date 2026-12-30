namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

public static class TwilioWebhook
{
    public const string KeyParam = "jvKey";
    public const string ActivityParam = "jvActivity";
    public const string CallSidParam = "jvCallSid";
    public const string FromParam = "jvFrom";
    public const string SourceParam = "jvSource";

    public const string EventRecording = "recordingStatusCallback";

    public sealed record Payload(
        Guid? ActivityId,
        string CallSid,
        string From,
        string Source,
        Guid? TenantId = null) : ITenantPayload;

    public static Jetveo.Runtime.Api.Data.BusinessUser Authenticate(
        Jetveo.Runtime.Api.Services.IHttpRequest request, AppDatabase db)
    {
        var tenancy = InboundAuth.Resolve(request, db, "v1/twilio/record-webhook");
        if (!tenancy.Ok)
            return null;
        using (TenantRun.Enter(tenancy.Tenant))
        {
            var providedKey = ReadQueryParam(request, KeyParam);
            if (!SecretMatches(providedKey))
            {
                App.Log.Warning("Twilio webhook rejected: missing or invalid jvKey");
                return null;
            }
            if (!WebhookSignatures.TwilioSignatureOk(request, db))
                return null;
            var callSid = ReadQueryParam(request, CallSidParam);
            var from = ReadQueryParam(request, FromParam);
            var source = ReadQueryParam(request, SourceParam);
            Guid? activityId = null;
            var activityRaw = ReadQueryParam(request, ActivityParam);
            if (!string.IsNullOrWhiteSpace(activityRaw) && Guid.TryParse(activityRaw, out var parsed))
                activityId = parsed;
            return App.Security.TechnicalUsers.Twilio.WithPayload(new Payload(activityId, callSid, from, source, tenancy.Tenant?.Id));
        }
    }

    public static string BuildCallbackUrl(string callSid, Guid? activityId, string source = null)
    {
        var baseUrl = TenantConfig.AmbientTwilio().PublicBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = App.Urls.HomePage.Generate();

        baseUrl = (baseUrl ?? "").TrimEnd('/');

        var query = new List<string>
        {
            $"{KeyParam}={Uri.EscapeDataString(TenantConfig.AmbientTwilio().WebhookSecret ?? "")}"
        };

        var tenantCode = TenantConfig.TenantCodeOf(TenantConfig.AmbientTenantId());
        if (!string.IsNullOrEmpty(tenantCode))
            query.Add($"{InboundAuth.TenantParam}={Uri.EscapeDataString(tenantCode)}");

        if (!string.IsNullOrWhiteSpace(callSid))
            query.Add($"{CallSidParam}={Uri.EscapeDataString(callSid)}");

        if (activityId.HasValue)
            query.Add($"{ActivityParam}={activityId.Value}");

        if (!string.IsNullOrWhiteSpace(source))
            query.Add($"{SourceParam}={Uri.EscapeDataString(source)}");

        return $"{baseUrl}/api/v1/twilio/record-webhook?{string.Join("&", query)}";
    }

    public static string ReadQueryParam(Jetveo.Runtime.Api.Services.IHttpRequest request, string name)
    {
        var actual = request.QueryParams.Names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        return actual == null ? null : request.QueryParams[actual];
    }

    public static bool SecretMatches(string provided)
    {
        var expected = WebhookSignatures.LocalOverride.TryGetValue("TwilioJvKey", out var overriddenKey) ? overriddenKey : TenantConfig.AmbientTwilio().WebhookSecret;

        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrEmpty(provided))
            return false;

        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(provided);

        return CryptographicOperations.FixedTimeEquals(a, b.Length == a.Length ? b : new byte[a.Length]) && a.Length == b.Length;
    }
}
