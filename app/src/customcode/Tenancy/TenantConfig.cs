namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

public static class TenantConfig
{
    public const string Smtp = "SMTP";
    public const string AiGateway = "AIGATEWAY";
    public const string Odorik = "ODORIK";
    public const string Twilio = "TWILIO";
    public const string Microsoft = "MICROSOFT";
    public const string Google = "GOOGLE";
    public const string Zoom = "ZOOM";
    public const string Meta = "META";
    public const string Konverzky = "KONVERZKY";
    public const string CalCom = "CALCOM";
    public const string Fireflies = "FIREFLIES";
    public const string Registries = "REGISTRIES";

    public const string Research = "RESEARCH";
    public const string Leads = "LEADS";
    public const string Telephony = "TELEPHONY";
    public const string Reports = "REPORTS";

    public static readonly HashSet<string> OperatorDefaults = new HashSet<string> { Smtp };

    public sealed class Row
    {
        public string Partner = "";
        public bool Exists;
        public bool Enabled;
        public string Url = "";
        public Dictionary<string, string> Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, string> Secrets = new Dictionary<string, string>();
        public string Opt(string name, string fallback = "") => Options.TryGetValue(name, out var v) && v.Length > 0 ? v : fallback ?? "";
        public bool Flag(string name, bool fallback) => Options.TryGetValue(name, out var v) && v.Length > 0
            ? v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
            : fallback;
        public string Secret(string name) => Secrets.TryGetValue(name, out var v) ? v ?? "" : "";
    }

    private sealed class TenantSnapshot
    {
        public Guid TenantId;
        public string Code = "";
        public string Country = "";
        public Dictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
    }

    private static volatile Dictionary<Guid, TenantSnapshot> snapshot = new Dictionary<Guid, TenantSnapshot>();
    private static DateTime loadedAt = DateTime.MinValue;
    private static readonly object loadGate = new object();
    private static readonly ConcurrentDictionary<Guid, Guid> currentByUser = new ConcurrentDictionary<Guid, Guid>();

    public static void Warm(AppDatabase db, bool force = false)
    {
        if (db == null) return;
        if (!force && (DateTime.Now - loadedAt).TotalSeconds < 30) return;
        lock (loadGate)
        {
            if (!force && (DateTime.Now - loadedAt).TotalSeconds < 30) return;
            try
            {
                var next = new Dictionary<Guid, TenantSnapshot>();
                foreach (var t in db.TenantSet.ToList())
                    next[t.Id] = new TenantSnapshot { TenantId = t.Id, Code = t.Code ?? "", Country = t.Country ?? "" };

                foreach (var r in db.TenantModuleSet.ToList().OrderBy(Rank))
                {
                    if (r.Tenant == null || r.Partner == null || !next.TryGetValue(r.Tenant.Id, out var s)) continue;
                    s.Rows[r.Partner.Code] = Read(r);
                }
                snapshot = next;
                loadedAt = DateTime.Now;
            }
            catch (Exception ex)
            {
                App.Log.Warning($"TenantConfig: settings snapshot not refreshed: {ex.Message}");
            }
        }
    }

    public static void Invalidate() => loadedAt = DateTime.MinValue;

    public static void RememberCurrent(Guid userId, Tenant tenant)
    {
        if (tenant == null) currentByUser.TryRemove(userId, out _);
        else currentByUser[userId] = tenant.Id;
    }

    public static Guid? AmbientTenantId() => AmbientTenantIdOf(ExecutingUser());

    public static Guid? AmbientTenantId(IBusinessContext ctx) => AmbientTenantIdOf(ctx?.User ?? ExecutingUser());

    private static Guid? AmbientTenantIdOf(BusinessUser user)
    {
        var run = TenantRun.AmbientId;
        if (run != null) return run;
        if (user == null) return null;
        if (user.Payload is ITenantPayload p && p.TenantId.HasValue) return p.TenantId;
        return currentByUser.TryGetValue(user.Id, out var id) ? id : (Guid?)null;
    }

    public static Tenant AmbientTenant(AppDatabase db)
    {
        if (db == null) return null;
        var run = TenantRun.Ambient(db);
        if (run != null) return run;
        var user = ExecutingUser();
        if (user == null) return null;
        try { return TenantContext.Current(db, new UserContext(user)); }
        catch (Exception) { return null; }
    }

    public static BusinessUser ExecutingUser() => AmbientUser.Current;

    public static Row RowOf(Guid? tenantId, string partner)
    {
        if (tenantId == null || !snapshot.TryGetValue(tenantId.Value, out var s) || !s.Rows.TryGetValue(partner, out var r))
            return new Row { Partner = partner };
        return r;
    }

    public static Row RowOf(AppDatabase db, Tenant tenant, string partner)
    {
        Warm(db);
        return RowOf(tenant?.Id, partner);
    }

    public static bool UsesInstance(Row row)
    {
        if (!OperatorDefaults.Contains(row.Partner)) return false;
        return !(row.Exists && row.Enabled);
    }

    public static string TenantCodeOf(Guid? tenantId) => tenantId != null && snapshot.TryGetValue(tenantId.Value, out var s) ? s.Code : "";

    public sealed class SmtpSettings
    {
        public bool Enabled; public string Server = ""; public int Port; public string Login = ""; public string Password = "";
        public string Email = ""; public string DisplayName = ""; public string Source = "";
    }

    public static SmtpSettings SmtpOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Smtp);
        if (UsesInstance(row))
        {
            var f = InstanceConfig.Emails();
            return new SmtpSettings { Enabled = f.Enabled, Server = f.Server, Port = f.Port, Login = f.Login, Password = f.Password, Email = f.Email, DisplayName = f.DisplayName, Source = "instance" };
        }
        if (!row.Exists) return new SmtpSettings { Source = "none" };
        int.TryParse(row.Opt("port", "587"), out var port);
        return new SmtpSettings
        {
            Enabled = row.Enabled && row.Opt("server").Length > 0,
            Server = row.Opt("server"),
            Port = port == 0 ? 587 : port,
            Login = row.Opt("login"),
            Password = row.Secret("password"),
            Email = row.Opt("email", row.Opt("login")),
            DisplayName = row.Opt("displayName", InstanceConfig.Emails().DisplayName),
            Source = "tenant " + TenantCodeOf(tenantId),
        };
    }

    public const string DefaultAiGatewayUrl = "";

    public const string DefaultOdorikUrl = "https://www.odorik.cz/api/v1";

    public sealed class AiGatewaySettings
    {
        public bool Enabled; public string BaseUrl = ""; public string ApiKey = ""; public string TenantCode = ""; public string Source = "";
    }

    public static AiGatewaySettings AiGatewayOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, AiGateway);
        var code = TenantCodeOf(tenantId);
        if (!row.Exists) return new AiGatewaySettings { TenantCode = code, Source = "none" };
        var key = row.Secret("apiKey");
        return new AiGatewaySettings
        {
            Enabled = row.Enabled && key.Length > 0,
            BaseUrl = row.Opt("url", row.Url.Length > 0 ? row.Url : DefaultAiGatewayUrl),
            ApiKey = key,
            TenantCode = code,
            Source = "tenant " + code,
        };
    }

    public sealed class OdorikSettings
    {
        public bool Enabled; public string BaseUrl = ""; public string Login = ""; public string Password = ""; public string WebhookKey = ""; public string Source = "";
    }

    public static OdorikSettings OdorikOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Odorik);
        if (!row.Exists) return new OdorikSettings { Source = "none" };
        return new OdorikSettings
        {
            Enabled = row.Enabled && row.Opt("login").Length > 0,
            BaseUrl = row.Opt("url", row.Url.Length > 0 ? row.Url : DefaultOdorikUrl),
            Login = row.Opt("login"),
            Password = row.Secret("password"),
            WebhookKey = row.Secret("webhookKey"),
            Source = "tenant " + TenantCodeOf(tenantId),
        };
    }

    public sealed class TwilioSettings
    {
        public bool Enabled; public string AccountSid = ""; public string AuthToken = ""; public string TokenSid = ""; public string TokenSecret = "";
        public string WebhookSecret = ""; public string PublicBaseUrl = ""; public string DefaultCountryCode = ""; public string SignatureAuthToken = "";
        public string Source = "";
    }

    public static TwilioSettings TwilioOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Twilio);
        if (!row.Exists) return new TwilioSettings { PublicBaseUrl = row.Opt("publicBaseUrl"), DefaultCountryCode = DefaultCountryCodeOf(tenantId), Source = "none" };
        return new TwilioSettings
        {
            Enabled = row.Enabled && row.Opt("accountSid").Length > 0,
            AccountSid = row.Opt("accountSid"),
            AuthToken = row.Secret("authToken"),
            TokenSid = row.Opt("tokenSid"),
            TokenSecret = row.Secret("tokenSecret"),
            WebhookSecret = row.Secret("webhookSecret"),
            PublicBaseUrl = row.Opt("publicBaseUrl"),
            DefaultCountryCode = row.Opt("defaultCountryCode", DefaultCountryCodeOf(tenantId)),
            SignatureAuthToken = row.Secret("signatureAuthToken"),
            Source = "tenant " + TenantCodeOf(tenantId),
        };
    }

    public sealed class OAuthAppSettings
    {
        public bool Enabled; public string AzureTenantId = ""; public string ClientId = ""; public string ClientSecret = ""; public string Authority = "";
        public string RedirectUri = ""; public string NotificationUrl = ""; public bool CalendarAutoPush; public bool CalendarOutboundEnabled;
        public string Source = "";

        public string RedirectURI => RedirectUri;
        public string TenantId => AzureTenantId;
    }

    public static OAuthAppSettings MicrosoftOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Microsoft);
        if (!row.Exists) return new OAuthAppSettings { Source = "none" };
        return new OAuthAppSettings
        {
            Enabled = row.Enabled && row.Opt("clientId").Length > 0,
            AzureTenantId = row.Opt("azureTenantId"),
            ClientId = row.Opt("clientId"),
            ClientSecret = row.Secret("clientSecret"),
            Authority = row.Opt("authority"),

            RedirectUri = row.Opt("redirectUri"),

            NotificationUrl = row.Opt("notificationUrl", OAuthState.InstanceBaseUrl() + "/api/v1/webhook/microsoft"),
            CalendarAutoPush = row.Flag("calendarAutoPush", false),
            CalendarOutboundEnabled = row.Flag("calendarOutboundEnabled", false),
            Source = "tenant " + TenantCodeOf(tenantId),
        };
    }

    public static OAuthAppSettings GoogleOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Google);
        if (!row.Exists) return new OAuthAppSettings { Source = "none" };
        return new OAuthAppSettings
        {
            Enabled = row.Enabled && row.Opt("clientId").Length > 0,
            ClientId = row.Opt("clientId"),
            ClientSecret = row.Secret("clientSecret"),
            RedirectUri = row.Opt("redirectUri"),
            CalendarOutboundEnabled = row.Flag("calendarOutboundEnabled", false),
            Source = "tenant " + TenantCodeOf(tenantId),
        };
    }

    public static OAuthAppSettings ZoomOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Zoom);
        if (!row.Exists) return new OAuthAppSettings { Source = "none" };
        return new OAuthAppSettings
        {
            Enabled = row.Enabled && row.Opt("clientId").Length > 0,
            ClientId = row.Opt("clientId"),
            ClientSecret = row.Secret("clientSecret"),
            RedirectUri = row.Opt("redirectUri"),
            Source = "tenant " + TenantCodeOf(tenantId),
        };
    }

    public static string WebhookSecretOf(Guid? tenantId, string partner)
    {
        var row = RowOf(tenantId, partner);
        if (!row.Exists || !row.Enabled) return "";
        return partner == Meta ? row.Secret("appSecret") : row.Secret("secret");
    }

    public static string WebhookKeyOf(Guid? tenantId, string partner)
    {
        var row = RowOf(tenantId, partner);
        return row.Exists && row.Enabled ? row.Secret("webhookKey") : "";
    }

    public static CompanyRegistry.RegistrySettings RegistriesOf(Guid? tenantId, CompanyRegistry.RegistrySettings instance)
    {
        var row = RowOf(tenantId, Registries);
        if (instance == null || !row.Exists || !row.Enabled) return instance;
        if (row.Opt("aresBaseUrl").Length > 0) instance.Ares.BaseUrl = row.Opt("aresBaseUrl");
        if (row.Opt("rpoBaseUrl").Length > 0) instance.Rpo.BaseUrl = row.Opt("rpoBaseUrl");
        if (row.Opt("openRegisterBaseUrl").Length > 0) instance.OpenRegister.BaseUrl = row.Opt("openRegisterBaseUrl");
        if (row.Opt("companiesHouseBaseUrl").Length > 0) instance.CompaniesHouse.BaseUrl = row.Opt("companiesHouseBaseUrl");
        if (row.Secret("openRegisterApiKey").Length > 0) instance.OpenRegister.ApiKey = row.Secret("openRegisterApiKey");
        if (row.Secret("companiesHouseApiKey").Length > 0) instance.CompaniesHouse.ApiKey = row.Secret("companiesHouseApiKey");
        return instance;
    }

    public static List<string> CandidateClientSecrets(string partner)
    {
        var list = new List<string>();
        void Add(string s) { if (!string.IsNullOrEmpty(s) && !list.Contains(s)) list.Add(s); }
        var ambient = partner == Google ? AmbientGoogle() : partner == Zoom ? AmbientZoom() : AmbientMicrosoft();
        Add(ambient.ClientSecret);
        foreach (var s in snapshot.Values)
            if (s.Rows.TryGetValue(partner, out var row) && row.Enabled)
                Add(row.Secret("clientSecret"));
        return list;
    }

    public static string DefaultCountryCodeOf(Guid? tenantId)
    {
        var row = RowOf(tenantId, Twilio);
        if (row.Exists && row.Opt("defaultCountryCode").Length > 0) return row.Opt("defaultCountryCode");
        if (tenantId != null && snapshot.TryGetValue(tenantId.Value, out var s))
        {
            var byCountry = CallingCode(s.Country);
            if (byCountry.Length > 0) return byCountry;
        }
        return DefaultCallingCode;
    }

    public const string DefaultCallingCode = "420";

    private static string CallingCode(string iso)
    {
        switch ((iso ?? "").Trim().ToUpperInvariant())
        {
            case "CZ": return "420";
            case "SK": return "421";
            case "DE": return "49";
            case "AT": return "43";
            case "PL": return "48";
            case "HU": return "36";
            case "GB": case "UK": return "44";
            case "US": return "1";
            default: return "";
        }
    }

    public static SmtpSettings AmbientSmtp() => SmtpOf(AmbientTenantId());
    public static OdorikSettings AmbientOdorik() => OdorikOf(AmbientTenantId());
    public static TwilioSettings AmbientTwilio() => TwilioOf(AmbientTenantId());
    public static OAuthAppSettings AmbientMicrosoft() => MicrosoftOf(AmbientTenantId());
    public static OAuthAppSettings AmbientGoogle() => GoogleOf(AmbientTenantId());
    public static OAuthAppSettings AmbientZoom() => ZoomOf(AmbientTenantId());
    public static SmtpSettings AmbientSmtp(IBusinessContext ctx) => SmtpOf(AmbientTenantId(ctx));
    public static OAuthAppSettings AmbientMicrosoft(IBusinessContext ctx) => MicrosoftOf(AmbientTenantId(ctx));
    public static OAuthAppSettings AmbientGoogle(IBusinessContext ctx) => GoogleOf(AmbientTenantId(ctx));
    public static OAuthAppSettings AmbientZoom(IBusinessContext ctx) => ZoomOf(AmbientTenantId(ctx));
    public static string AmbientDefaultCountryCode() => DefaultCountryCodeOverride?.Invoke() ?? DefaultCountryCodeOf(AmbientTenantId());

    internal static Func<string> DefaultCountryCodeOverride = null;

    public static Guid? TenantIdOf(Activity activity)
        => (activity?.Deal?.Tenant ?? activity?.Tenant)?.Id ?? AmbientTenantId();

    public static int Rank(TenantModule r) => (r.Enabled ? 2 : 0)
        + (string.IsNullOrEmpty(r.Options) && string.IsNullOrEmpty(r.Secrets) && string.IsNullOrEmpty(r.Url)
           && string.IsNullOrEmpty(r.ApiKey) && string.IsNullOrEmpty(r.RemoteTenantCode) ? 0 : 1);

    public static TenantModule Ensure(AppDatabase db, Tenant tenant, Module partner)
    {
        if (tenant == null || partner == null) throw new BusinessException(App.Translations.Tenancy.ChooseTenantPartner);
        var rows = db.TenantModuleSet.Where(r => r.Tenant == tenant && r.Partner == partner).ToList();
        var row = rows.OrderByDescending(Rank).FirstOrDefault();
        if (row != null)
        {
            foreach (var twin in rows.Where(x => x.Id != row.Id && Rank(x) == 0))
                db.TenantModuleSet.Delete(twin);
            return row;
        }
        return db.TenantModuleSet.Add(new TenantModule
        {
            Tenant = tenant,
            Partner = partner,
            Name = $"{tenant.Code} {partner.Code}",
            Url = "",
            ApiKey = "",
            RemoteTenantCode = "",
            Enabled = false,
            Note = "",
            Options = "",
            Secrets = "",
        });
    }

    public static Dictionary<string, string> ParseOptions(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var at = line.IndexOf('=');
            if (at <= 0) continue;
            d[line.Substring(0, at).Trim()] = line.Substring(at + 1).Trim();
        }
        return d;
    }

    public static string FormatOptions(IReadOnlyDictionary<string, string> options)
        => string.Join("\n", options.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Replace("\n", " ").Trim()}"));

    public static void SetOptions(TenantModule row, IReadOnlyDictionary<string, string> values)
    {
        var d = ParseOptions(row.Options);
        foreach (var kv in values)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) d.Remove(kv.Key);
            else d[kv.Key] = kv.Value.Trim();
        }
        row.Options = FormatOptions(d);
    }

    private static Row Read(TenantModule r) => new Row
    {
        Partner = r.Partner?.Code ?? "",
        Exists = true,
        Enabled = r.Enabled,
        Url = r.Url ?? "",
        Options = ParseOptions(r.Options),
        Secrets = TenantSecrets.Read(r),
    };
}
