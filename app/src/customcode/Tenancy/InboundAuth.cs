namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

public static class InboundAuth
{
    public const string TenantParam = "tenant";
    public const string KeyParam = "key";

    private static readonly ConcurrentDictionary<string, DateTime> lastWarned = new ConcurrentDictionary<string, DateTime>();

    public static string Query(IHttpRequest request, string name)
    {
        try
        {
            var key = request?.QueryParams?.Names?.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrEmpty(key) ? null : request.QueryParams[key];
        }
        catch (Exception) { return null; }
    }

    public sealed class Resolution
    {
        public Tenant Tenant;
        public string Refused;
        public bool Ok => Tenant != null;
    }

    public static Resolution Resolve(IHttpRequest request, AppDatabase db, string endpoint)
    {

        TenantConfig.Warm(db);
        var code = (Query(request, TenantParam) ?? "").Trim().ToUpperInvariant();
        if (code.Length == 0)
            return Refuse(endpoint, $"no ?{TenantParam}= in the address");
        var tenant = db.TenantSet.FirstOrDefault(t => t.Code == code);
        if (tenant == null || !tenant.Active)
            return Refuse(endpoint, $"unknown or inactive tenant '{code}'");
        if (IsSuspended(db, tenant))
            return Refuse(endpoint, $"tenant {code} is suspended");
        return new Resolution { Tenant = tenant };
    }

    public static bool KeyMatches(IHttpRequest request, Resolution r, string partner, string endpoint)
    {
        if (r?.Tenant == null) return false;
        var expected = TenantConfig.WebhookKeyOf(r.Tenant.Id, partner);
        if (expected.Length == 0)
        {
            WarnOnce("nokey:" + endpoint + r.Tenant.Code, $"InboundAuth[{endpoint}]: tenant {r.Tenant.Code} has no webhook key for {partner} - refused.");
            return false;
        }
        var ok = FixedEquals(expected, Query(request, KeyParam) ?? "");
        if (!ok) WarnOnce("badkey:" + endpoint + r.Tenant.Code, $"InboundAuth[{endpoint}]: wrong webhook key for tenant {r.Tenant.Code}.");
        return ok;
    }

    public static BusinessUser WithTenant(BusinessUser technicalUser, Resolution r)
    {
        if (technicalUser == null || r?.Tenant == null) return null;
        return technicalUser.WithPayload(new TenantPayload(r.Tenant.Id, r.Tenant.Code, null));
    }

    public static BusinessUser LeadForm(IHttpRequest request, AppDatabase db)
    {
        var system = App.Security.TechnicalUsers.System;
        var key = (ApiAuth.HeaderValue(request) ?? "").Trim();
        var row = ApiAuth.Find(db, key, ApiTokenType.INBOUND) ?? ApiAuth.Find(db, key, ApiTokenType.PARTNER);
        if (row == null || IsSuspended(db, row.Tenant)) return null;
        return system.WithPayload(new TenantPayload(row.Tenant.Id, row.Tenant.Code, row.Id));
    }

    public static BusinessUser Fireflies(IHttpRequest request, AppDatabase db)
    {
        const string endpoint = "v1/fireflies/webhook";
        var header = WebhookSignatures.Header(request, "x-hub-signature") ?? "";
        var r = Resolve(request, db, endpoint);
        if (!r.Ok)
            return null;
        var tenant = r.Tenant;
        var key = TenantConfig.WebhookKeyOf(tenant.Id, TenantConfig.Fireflies);
        if (key.Length > 0 && FixedEquals(key, Query(request, KeyParam) ?? ""))
            return FirefliesUser(header, tenant.Id);
        if (header.Length == 0)
            return null;
        var secrets = db.TenantMembershipSet
            .Where(m => m.Tenant == tenant && m.Active && m.User.FirefliesWebhookToken != null && m.User.FirefliesWebhookToken != "")
            .Select(m => m.User.FirefliesWebhookToken).ToList();
        if (secrets.Count > 0)
        {
            string body = "";
            try { body = request.Body.AsString() ?? ""; } catch (Exception) { }
            if (secrets.Any(s => { var v = WebhookSignatures.VerifyBody("Fireflies", body, header, s); return v.Ok && !v.Unverified; }))
                return FirefliesUser(header, tenant.Id);
        }
        WarnOnce("ffsig:" + tenant.Code, $"InboundAuth[{endpoint}]: neither the webhook key nor a member's Fireflies webhook secret of {tenant.Code} matches - refused.");
        return null;
    }

    private static BusinessUser FirefliesUser(string signature, Guid? tenantId)
        => App.Security.TechnicalUsers.Fireflies.WithPayload(new FirefliesApiPayload(signature, tenantId));

    public static BusinessUser Odorik(IHttpRequest request, AppDatabase db, OdorikDto.FileWebhook payload)
    {
        const string endpoint = "odorik-webhook";
        var r = Resolve(request, db, endpoint);
        if (!r.Ok || !KeyMatches(request, r, TenantConfig.Odorik, endpoint))
            return null;
        if (payload != null)
            payload.TenantId = r.Tenant?.Id;
        return App.Security.TechnicalUsers.Odorik.WithPayload(payload);
    }

    public static Tenant TenantOf(AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User?.Payload is ITenantPayload p && p.TenantId.HasValue)
            return db.TenantSet.FirstOrDefault(t => t.Id == p.TenantId.Value);
        return null;
    }

    public static bool IsSuspended(AppDatabase db, Tenant tenant)
    {
        if (tenant == null) return false;
        var id = tenant.Id;
        return db.TenantSubscriptionSet.Any(s => s.Tenant.Id == id && s.SuspendedAt != null);
    }

    public static string UrlFor(string route, Tenant tenant, string key = null)
    {
        var baseUrl = (App.Urls.HomePage.Generate() ?? "").TrimEnd('/');
        var q = $"{TenantParam}={Uri.EscapeDataString(tenant?.Code ?? "")}";
        if (!string.IsNullOrEmpty(key)) q += $"&{KeyParam}={Uri.EscapeDataString(key)}";
        return $"{baseUrl}/api/{route.TrimStart('/')}?{q}";
    }

    public static string NewKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static Resolution Refuse(string endpoint, string why)
    {
        WarnOnce("refused:" + endpoint + why, $"InboundAuth[{endpoint}]: refused - {why}.");
        return new Resolution { Refused = why };
    }

    private static void WarnOnce(string key, string message)
    {
        var now = DateTime.Now;
        if (lastWarned.TryGetValue(key, out var last) && (now - last).TotalHours < 1) return;
        lastWarned[key] = now;
        App.Log.Warning(message);
    }

    public static bool FixedEquals(string a, string b)
    {
        if (a == null || b == null) return false;
        var x = Encoding.UTF8.GetBytes(a);
        var y = Encoding.UTF8.GetBytes(b);
        return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
    }
}
