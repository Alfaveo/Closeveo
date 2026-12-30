namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

public static class WebhookSignatures
{
    public const string ProviderMeta = "Meta";
    public const string ProviderKonverzky = "Konverzky";
    public const string ProviderCalCom = "CalCom";
    public const string ProviderTwilio = "Twilio";

    public const string HeaderMeta = "X-Hub-Signature-256";
    public const string HeaderCalCom = "X-Cal-Signature-256";

    public const string HeaderKonverzky = "X-Konverzka-Signature";
    public const string HeaderTwilio = "X-Twilio-Signature";

    public const string EventSignature = "signature";
    public const string StateWarningNoSecret = "Warning: no secret configured - the call was accepted unverified";
    public const string StateErrorMissing = "Error: signature missing";
    public const string StateErrorInvalid = "Error: signature invalid";

    public static readonly TimeSpan WarningEvery = TimeSpan.FromHours(24);

    public sealed class Verdict
    {
        public bool Ok;

        public bool Unverified;
        public string Detail = "";
        public static Verdict Accept(string detail = "") => new Verdict { Ok = true, Detail = detail };
        public static Verdict Refuse(string detail) => new Verdict { Ok = false, Detail = detail };
    }

    public static readonly Dictionary<string, string> LocalOverride = new Dictionary<string, string>();

    public static string SecretFor(string provider)
    {
        if (LocalOverride.TryGetValue(provider, out var overridden))
            return overridden ?? "";

        string configured = null;
        try
        {
            switch (provider)
            {

                case ProviderMeta: configured = TenantConfig.WebhookSecretOf(TenantConfig.AmbientTenantId(), TenantConfig.Meta); break;
                case ProviderKonverzky: configured = TenantConfig.WebhookSecretOf(TenantConfig.AmbientTenantId(), TenantConfig.Konverzky); break;
                case ProviderCalCom: configured = TenantConfig.WebhookSecretOf(TenantConfig.AmbientTenantId(), TenantConfig.CalCom); break;
                case ProviderTwilio: configured = TenantConfig.AmbientTwilio().SignatureAuthToken; break;
            }
        }
        catch (Exception ex)
        {
            App.Log.Warning($"WebhookSignatures: the secret of {provider} could not be read from the Feature configuration: {ex.Message}");
        }
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        var env = Environment.GetEnvironmentVariable("JV_WEBHOOK_SECRET_" + provider.ToUpperInvariant());
        return string.IsNullOrWhiteSpace(env) ? "" : env.Trim();
    }

    public static Verdict VerifyBody(string provider, string body, string signatureHeader, string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return new Verdict { Ok = true, Unverified = true, Detail = "no secret configured" };

        if (string.IsNullOrWhiteSpace(signatureHeader))
            return Verdict.Refuse(StateErrorMissing);

        var expected = HexHmacSha256(secret, body ?? "");
        var provided = signatureHeader.Trim();
        if (provided.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            provided = provided.Substring("sha256=".Length);

        return FixedTimeEquals(expected, provided.ToLowerInvariant())
            ? Verdict.Accept("signature verified")
            : Verdict.Refuse(StateErrorInvalid);
    }

    public static string TwilioSignature(string authToken, string url, IEnumerable<KeyValuePair<string, string>> formParams)
    {
        var sb = new StringBuilder(url ?? "");
        foreach (var p in (formParams ?? Enumerable.Empty<KeyValuePair<string, string>>()).OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append(p.Key).Append(p.Value);
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken ?? ""));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static Verdict VerifyTwilio(string url, IEnumerable<KeyValuePair<string, string>> formParams, string signatureHeader, string authToken)
    {
        if (string.IsNullOrEmpty(authToken))
            return new Verdict { Ok = true, Unverified = true, Detail = "no secret configured" };
        if (string.IsNullOrWhiteSpace(signatureHeader))
            return Verdict.Refuse(StateErrorMissing);
        var expected = TwilioSignature(authToken, url, formParams);
        return FixedTimeEquals(expected, signatureHeader.Trim())
            ? Verdict.Accept("signature verified")
            : Verdict.Refuse(StateErrorInvalid);
    }

    public static string HexHmacSha256(string secret, string body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret ?? ""));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body ?? ""))).ToLowerInvariant();
    }

    public static List<KeyValuePair<string, string>> ParseForm(string body)
    {
        var list = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrWhiteSpace(body))
            return list;
        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            var key = i < 0 ? part : part.Substring(0, i);
            var value = i < 0 ? "" : part.Substring(i + 1);
            list.Add(new KeyValuePair<string, string>(Uri.UnescapeDataString(key.Replace('+', ' ')), Uri.UnescapeDataString(value.Replace('+', ' '))));
        }
        return list;
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a ?? "");
        var y = Encoding.UTF8.GetBytes(b ?? "");
        return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
    }

    public static string Header(IHttpRequest request, string name)
    {
        if (request?.Headers == null)
            return null;
        var actual = request.Headers.Names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        return actual == null ? null : request.Headers[actual];
    }

    private static string HeaderFor(string provider) => provider switch
    {
        ProviderMeta => HeaderMeta,
        ProviderCalCom => HeaderCalCom,
        ProviderKonverzky => HeaderKonverzky,
        ProviderTwilio => HeaderTwilio,
        _ => throw new ArgumentException("Unknown webhook provider " + provider),
    };

    public static BusinessUser Authenticate(IHttpRequest request, AppDatabase db, string provider, BusinessUser user)
    {
        var tenancy = InboundAuth.Resolve(request, db, provider);
        if (!tenancy.Ok)
            return null;
        using (TenantRun.Enter(tenancy.Tenant))
        {
            string body = "";
            try
            {
                body = request?.Body?.AsString() ?? "";
            }
            catch (Exception ex)
            {
                App.Log.Warning($"WebhookSignatures[{provider}]: the body could not be read for the signature: {ex.Message}");
            }

            var verdict = VerifyBody(provider, body, Header(request, HeaderFor(provider)), SecretFor(provider));

            if (verdict.Ok && verdict.Unverified && !HasOwnKey(request, tenancy, PartnerOf(provider)))
                verdict = Verdict.Refuse("no signing secret and no valid webhook key for the tenant");
            return InboundAuth.WithTenant(Decide(db, provider, verdict, body, user), tenancy);
        }
    }

    static bool HasOwnKey(IHttpRequest request, InboundAuth.Resolution r, string partner)
    {
        if (r == null || r.Tenant == null) return false;
        var expected = TenantConfig.WebhookKeyOf(r.Tenant.Id, partner);
        return expected.Length > 0 && InboundAuth.FixedEquals(expected, InboundAuth.Query(request, InboundAuth.KeyParam) ?? "");
    }

    public static string PartnerOf(string provider)
    {
        switch (provider)
        {
            case ProviderMeta: return TenantConfig.Meta;
            case ProviderKonverzky: return TenantConfig.Konverzky;
            case ProviderCalCom: return TenantConfig.CalCom;
            case ProviderTwilio: return TenantConfig.Twilio;
            default: return provider ?? "";
        }
    }

    public static bool TwilioSignatureOk(IHttpRequest request, AppDatabase db)
    {
        var secret = SecretFor(ProviderTwilio);
        string body = "";
        try
        {
            body = request?.Body?.AsString() ?? "";
        }
        catch (Exception ex)
        {
            App.Log.Warning($"WebhookSignatures[Twilio]: the form body could not be read for the signature: {ex.Message}");
        }
        var verdict = VerifyTwilio(PublicUrl(request), ParseForm(body), Header(request, HeaderTwilio), secret);
        return Decide(db, ProviderTwilio, verdict, body, App.Security.TechnicalUsers.Twilio) != null;
    }

    public static string PublicUrl(IHttpRequest request) => PublicUrl(request?.Path, request?.QueryString);

    public static string PublicUrl(string requestPath, string queryString)
    {
        var baseUrl = "";
        try { baseUrl = TenantConfig.AmbientTwilio().PublicBaseUrl ?? ""; } catch { }
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            try { baseUrl = App.Urls.HomePage.Generate() ?? ""; } catch { }
        }
        baseUrl = baseUrl.TrimEnd('/');
        var path = requestPath ?? "";
        if (!path.StartsWith("/")) path = "/" + path;
        var query = queryString ?? "";
        if (query.Length > 0 && !query.StartsWith("?")) query = "?" + query;
        return baseUrl + path + query;
    }

    private static BusinessUser Decide(AppDatabase db, string provider, Verdict verdict, string body, BusinessUser user)
    {
        if (verdict.Ok && !verdict.Unverified)
            return user;

        if (verdict.Ok)
        {
            WarnUnverified(db, provider);
            return user;
        }

        App.Log.Warning($"WebhookSignatures[{provider}]: refused - {verdict.Detail}");
        WriteRow(db, provider, verdict.Detail, body);
        return null;
    }

    public static void WarnUnverified(AppDatabase db, string provider)
    {
        try
        {
            if (db == null)
                return;
            var since = DateTime.Now.Subtract(WarningEvery);
            var recent = db.WebhookHistorySet.Any(w => w.Source == provider && w.EventType == EventSignature
                && w.State.StartsWith("Warning") && w.ReceivedAt > since);
            if (recent)
                return;
            WriteRow(db, provider, StateWarningNoSecret, "");
            App.Log.Warning($"WebhookSignatures[{provider}]: no secret is configured - an unsigned call needs the company's webhook key (Settings › Modules)");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"WebhookSignatures[{provider}]: the warning row could not be checked: {ex.Message}");
        }
    }

    private static AppDatabase HistoryDb() =>
        ((IJetveoDatabaseProvider<AppDatabase>)App.Services.GetService(typeof(IJetveoDatabaseProvider<AppDatabase>)))
            .CreateDbContextForUser(App.Security.TechnicalUsers.System);

    private static void WriteRow(AppDatabase authDb, string provider, string state, string body)
    {
        try
        {
            if (authDb == null)
                return;
            var db = HistoryDb();
            db.WebhookHistorySet.Add(new WebhookHistory
            {
                Source = provider,
                ExternalId = "",
                EventType = EventSignature,
                Name = $"{provider} webhook signature",
                Payload = body == null ? "" : (body.Length > 4000 ? body.Substring(0, 4000) : body),
                ReceivedAt = DateTime.Now,
                State = state ?? "",
            });
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"WebhookSignatures[{provider}]: the history row '{state}' could not be written: {ex.Message}");
        }
    }

    public sealed class ProviderState
    {
        public string Provider = "";
        public bool SecretSet;
        public string Header = "";
    }

    public static List<ProviderState> States() =>
        new[] { ProviderMeta, ProviderKonverzky, ProviderCalCom, ProviderTwilio }
            .Select(p => new ProviderState { Provider = p, SecretSet = SecretFor(p).Length > 0, Header = HeaderFor(p) })
            .ToList();
}
