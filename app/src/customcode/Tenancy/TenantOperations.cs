namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

public static class TenantIntegrationAdmin
{
    public sealed class PartnerSpec
    {
        public string Code = "";
        public string Title = "";
        public string[] Options = new string[0];
        public string[] Secrets = new string[0];

        public string Route = "";

        public bool KeyInUrl;
    }

    public static readonly PartnerSpec[] Specs =
    {
        new PartnerSpec { Code = TenantConfig.Smtp, Title = "Application mailer (SMTP)", Options = new[] { "server", "port", "login", "email", "displayName", "userMailboxes" }, Secrets = new[] { "password" } },
        new PartnerSpec { Code = TenantConfig.AiGateway, Title = "AI gateway key", Options = new[] { "url" }, Secrets = new[] { "apiKey" } },
        new PartnerSpec { Code = TenantConfig.Odorik, Title = "Odorik telephony", Options = new[] { "url", "login" }, Secrets = new[] { "password", "webhookKey" }, Route = "odorik-webhook", KeyInUrl = true },
        new PartnerSpec { Code = TenantConfig.Twilio, Title = "Twilio telephony", Options = new[] { "accountSid", "tokenSid", "defaultCountryCode", "publicBaseUrl" }, Secrets = new[] { "authToken", "tokenSecret", "webhookSecret", "signatureAuthToken" } },
        new PartnerSpec { Code = TenantConfig.Microsoft, Title = "Microsoft 365 app", Options = new[] { "azureTenantId", "clientId", "authority", "redirectUri", "calendarAutoPush", "calendarOutboundEnabled", "notificationUrl" }, Secrets = new[] { "clientSecret" } },
        new PartnerSpec { Code = TenantConfig.Google, Title = "Google app", Options = new[] { "clientId", "redirectUri", "calendarOutboundEnabled" }, Secrets = new[] { "clientSecret" } },
        new PartnerSpec { Code = TenantConfig.Zoom, Title = "Zoom app", Options = new[] { "clientId", "redirectUri" }, Secrets = new[] { "clientSecret" } },
        new PartnerSpec { Code = TenantConfig.Meta, Title = "Meta lead ads", Options = new[] { "pageIds" }, Secrets = new[] { "appSecret", "verifyToken", "webhookKey" }, Route = "meta-lead-webhook" },
        new PartnerSpec { Code = TenantConfig.Konverzky, Title = "Konverzky", Secrets = new[] { "secret", "webhookKey" }, Route = "webhook-konverzky" },
        new PartnerSpec { Code = TenantConfig.CalCom, Title = "cal.com", Secrets = new[] { "secret", "webhookKey" }, Route = "calendar-lead-form" },
        new PartnerSpec { Code = TenantConfig.Fireflies, Title = "Fireflies", Secrets = new[] { "webhookKey" }, Route = "v1/fireflies/webhook", KeyInUrl = true },
        new PartnerSpec { Code = TenantConfig.Registries, Title = "Company registries", Options = new[] { "aresBaseUrl", "rpoBaseUrl", "openRegisterBaseUrl", "companiesHouseBaseUrl" }, Secrets = new[] { "openRegisterApiKey", "companiesHouseApiKey" } },
    };

    public static Module PartnerOf(string code)
        => Module.AllEntries.ToList().FirstOrDefault(p => p.Code == (code ?? "").Trim().ToUpperInvariant())
           ?? throw new BusinessException(Texts.Format(App.Translations.Tenancy.UnknownIntegrationPartner, code));

    public static Tenant TargetOf(AppDatabase db, IBusinessContext ctx, Tenant named)
    {
        var current = TenantContext.RequireCurrent(db, ctx);
        if (named == null || named.Id == current.Id) return current;
        Operator.Require(db, ctx);
        return named;
    }

    public static string Configure(AppDatabase db, IBusinessContext ctx, Tenant tenant, string partnerCode,
        IDictionary<string, string> options, IDictionary<string, string> secrets, bool enabled, string url = null)
    {
        var t = TargetOf(db, ctx, tenant);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, t);
        var partner = PartnerOf(partnerCode);
        var row = TenantConfig.Ensure(db, t, partner);
        if (options != null)
            TenantConfig.SetOptions(row, options.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value));
        var changedSecrets = new List<string>();
        foreach (var kv in secrets ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrEmpty(kv.Value)) continue;
            TenantSecrets.Set(row, kv.Key, kv.Value == "-" ? "" : kv.Value);
            changedSecrets.Add(kv.Key);
        }
        if (url != null) row.Url = url.Trim();
        row.Enabled = enabled;
        db.SaveChanges();
        TenantConfig.Invalidate();
        App.Log.Info($"TenantIntegrationAdmin: {t.Code}/{partner.Code} configured by {ctx?.User?.Name} (enabled={enabled}, secrets changed: {(changedSecrets.Count == 0 ? "none" : string.Join(", ", changedSecrets))}).");
        return Texts.Format(enabled ? App.Translations.Tenancy.IntSaved : App.Translations.Tenancy.IntSavedOff, partner.Name, t.Name, t.Code)
            + (changedSecrets.Count == 0 ? "" : " " + Texts.Format(App.Translations.Tenancy.SecretsStored, string.Join(", ", changedSecrets)));
    }

    public static string ConfigureSmtp(AppDatabase db, IBusinessContext ctx, Tenant tenant, string server, long port, string login, string email, string displayName, string password, bool enabled, bool userMailboxes = false)
        => Configure(db, ctx, tenant, TenantConfig.Smtp,
            Opt(("server", server), ("port", port > 0 ? port.ToString() : ""), ("login", login), ("email", email), ("displayName", displayName), ("userMailboxes", userMailboxes ? "true" : "false")),
            Opt(("password", password)), enabled);

    public static string ConfigureAiGateway(AppDatabase db, IBusinessContext ctx, Tenant tenant, string url, string apiKey, bool enabled)
        => Configure(db, ctx, tenant, TenantConfig.AiGateway, Opt(("url", url)), Opt(("apiKey", apiKey)), enabled);

    public static string ConfigureOdorik(AppDatabase db, IBusinessContext ctx, Tenant tenant, string url, string login, string password, bool enabled)
        => Configure(db, ctx, tenant, TenantConfig.Odorik, Opt(("url", url), ("login", login)), Opt(("password", password)), enabled);

    public static string ConfigureTwilio(AppDatabase db, IBusinessContext ctx, Tenant tenant, string accountSid, string tokenSid, string defaultCountryCode,
        string authToken, string tokenSecret, string webhookSecret, string signatureAuthToken, bool enabled, string publicBaseUrl = null)
        => Configure(db, ctx, tenant, TenantConfig.Twilio, Opt(("accountSid", accountSid), ("tokenSid", tokenSid), ("defaultCountryCode", defaultCountryCode ?? ""), ("publicBaseUrl", publicBaseUrl ?? "")),
            Opt(("authToken", authToken), ("tokenSecret", tokenSecret), ("webhookSecret", webhookSecret), ("signatureAuthToken", signatureAuthToken)), enabled);

    public static string ConfigureMicrosoft(AppDatabase db, IBusinessContext ctx, Tenant tenant, string azureTenantId, string clientId, string authority,
        string clientSecret, bool calendarAutoPush, bool calendarOutboundEnabled, bool enabled, string redirectUri = null)
        => Configure(db, ctx, tenant, TenantConfig.Microsoft,
            Opt(("azureTenantId", azureTenantId), ("clientId", clientId), ("authority", authority), ("redirectUri", redirectUri), ("calendarAutoPush", calendarAutoPush ? "true" : "false"), ("calendarOutboundEnabled", calendarOutboundEnabled ? "true" : "false")),
            Opt(("clientSecret", clientSecret)), enabled);

    public static string ConfigureGoogle(AppDatabase db, IBusinessContext ctx, Tenant tenant, string clientId, string clientSecret, bool calendarOutboundEnabled, bool enabled, string redirectUri = null)
        => Configure(db, ctx, tenant, TenantConfig.Google, Opt(("clientId", clientId), ("redirectUri", redirectUri), ("calendarOutboundEnabled", calendarOutboundEnabled ? "true" : "false")), Opt(("clientSecret", clientSecret)), enabled);

    public static string ConfigureZoom(AppDatabase db, IBusinessContext ctx, Tenant tenant, string clientId, string clientSecret, bool enabled, string redirectUri = null)
        => Configure(db, ctx, tenant, TenantConfig.Zoom, Opt(("clientId", clientId), ("redirectUri", redirectUri)), Opt(("clientSecret", clientSecret)), enabled);

    public static string ConfigureInquirySource(AppDatabase db, IBusinessContext ctx, Tenant tenant, string partnerCode, string secret, string verifyToken, string pageIds, bool enabled)
    {
        var code = (partnerCode ?? "").Trim().ToUpperInvariant();
        if (code != TenantConfig.Meta && code != TenantConfig.Konverzky && code != TenantConfig.CalCom)
            throw new BusinessException(App.Translations.Tenancy.ChooseMetaKonverzkyCalcom);
        return code == TenantConfig.Meta
            ? Configure(db, ctx, tenant, code, Opt(("pageIds", pageIds)), Opt(("appSecret", secret), ("verifyToken", verifyToken)), enabled)
            : Configure(db, ctx, tenant, code, null, Opt(("secret", secret)), enabled);
    }

    public static string ConfigureRegistries(AppDatabase db, IBusinessContext ctx, Tenant tenant, string openRegisterApiKey, string companiesHouseApiKey, bool enabled)
        => Configure(db, ctx, tenant, TenantConfig.Registries, null, Opt(("openRegisterApiKey", openRegisterApiKey), ("companiesHouseApiKey", companiesHouseApiKey)), enabled);

    public static string ConfigureResearch(AppDatabase db, IBusinessContext ctx, string searchTool, long runs, long searches, long fetches, long turns, long seconds, bool enabled)
        => Configure(db, ctx, null, TenantConfig.Research,
            Opt(("searchTool", searchTool), ("maxRunsPerDay", runs > 0 ? runs.ToString() : ""), ("maxSearchesPerRun", searches > 0 ? searches.ToString() : ""),
                ("maxFetchesPerRun", fetches > 0 ? fetches.ToString() : ""), ("maxTurnsPerRun", turns > 0 ? turns.ToString() : ""), ("maxSecondsPerRun", seconds > 0 ? seconds.ToString() : "")),
            null, enabled);

    public static string ConfigureReports(AppDatabase db, IBusinessContext ctx, bool salesResults, bool pipelinePlan, bool partnerSales, bool aiCosts, bool enabled)
        => Configure(db, ctx, null, TenantConfig.Reports,
            Opt(("salesResults", B(salesResults)), ("pipelinePlan", B(pipelinePlan)), ("partnerSales", B(partnerSales)), ("aiCosts", B(aiCosts))),
            null, enabled);

    static string B(bool v) => v ? "true" : "false";

    public static string SwitchCompanyModule(AppDatabase db, IBusinessContext ctx, string code, bool enabled)
    {
        var t = TargetOf(db, ctx, null);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, t);
        if (code == "ORDERS") t.OrdersEnabled = enabled;
        else if (code == "MACHINES") t.MachinesEnabled = enabled;
        else throw new BusinessException(App.Translations.Tenancy.ChooseIntegration);
        db.SaveChanges();
        App.Log.Info($"TenantIntegrationAdmin: {t.Code}/{code} switched {(enabled ? "on" : "off")} by {ctx?.User?.Name}.");
        return Texts.Format(enabled ? App.Translations.Tenancy.IntSaved : App.Translations.Tenancy.IntSavedOff, PartnerOf(code).Name, t.Name, t.Code);
    }

    public static string ConfigureOrders(AppDatabase db, IBusinessContext ctx, bool enabled, bool watchRetention)
    {
        var t = TargetOf(db, ctx, null);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, t);
        t.RetentionEnabled = watchRetention;
        var message = SwitchCompanyModule(db, ctx, "ORDERS", enabled);
        return message + " " + Texts.Format(App.Translations.Retention.OptionSaved,
            watchRetention ? App.Translations.Retention.On : App.Translations.Retention.Off);
    }

    public static string SwitchModule(AppDatabase db, IBusinessContext ctx, string code, bool enabled)
    {
        code = (code ?? "").Trim().ToUpperInvariant();
        if (code == "ORDERS" || code == "MACHINES") return SwitchCompanyModule(db, ctx, code, enabled);
        if (ModuleCatalog.IsSystem(code))
        {
            var t = TargetOf(db, ctx, null);
            Access.RequireOn(ctx, db, Permission.IntegrationsManage, t);
            var targets = ModuleCatalog.ConnectionsOf(db, t, code);
            if (enabled && targets.Count == 0) throw new BusinessException(App.Translations.Modules.NoConnectionYet);
            var incomplete = enabled ? targets.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.Url) || string.IsNullOrWhiteSpace(x.ApiKey) || !ErpTargets.CodeIsSound(x.Code)) : null;
            if (incomplete != null) throw new BusinessException(Texts.Format(App.Translations.Modules.ConnectionIncomplete, incomplete.Name));
            foreach (var x in targets) x.Enabled = enabled;
            db.SaveChanges();
            App.Log.Info($"TenantIntegrationAdmin: {t.Code}/{code} connections switched {(enabled ? "on" : "off")} by {ctx?.User?.Name}.");
            return Texts.Format(enabled ? App.Translations.Tenancy.IntSaved : App.Translations.Tenancy.IntSavedOff, PartnerOf(code).Name, t.Name, t.Code);
        }
        return Configure(db, ctx, null, code, null, null, enabled);
    }

    public static string NewWebhookKey(AppDatabase db, IBusinessContext ctx, Tenant tenant, string partnerCode)
    {
        var spec = Specs.FirstOrDefault(s => s.Code == (partnerCode ?? "").Trim().ToUpperInvariant() && s.Route.Length > 0)
            ?? throw new BusinessException(App.Translations.Tenancy.PartnerCallsWebhookOurs);
        var t = TargetOf(db, ctx, tenant);
        var key = InboundAuth.NewKey();

        var partner = PartnerOf(spec.Code);
        var existing = db.TenantModuleSet.Where(r => r.Tenant == t && r.Partner == partner).ToList().OrderByDescending(TenantConfig.Rank).FirstOrDefault();
        var wasNew = existing == null || (string.IsNullOrEmpty(existing.Options) && string.IsNullOrEmpty(existing.Secrets));
        Configure(db, ctx, t, spec.Code, null, new Dictionary<string, string> { ["webhookKey"] = key }, wasNew || existing.Enabled);
        return Texts.Format(App.Translations.Tenancy.WebhookUrl, TitleOf(spec), t.Code, InboundAuth.UrlFor(spec.Route, t, key));
    }

    public static string Disable(AppDatabase db, IBusinessContext ctx, TenantModule row)
    {
        if (row == null) throw new BusinessException(App.Translations.Tenancy.ThereIntegrationSwitchOff);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, row.Tenant);
        row.Enabled = false;
        db.SaveChanges();
        TenantConfig.Invalidate();
        return Texts.Format(App.Translations.Tenancy.IntSwitchedOff, row.Partner?.Name, row.Tenant?.Code);
    }

    public static string WebhookAddressesHtml(AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return "<p>" + E(App.Translations.Tenancy.HeadingNotMember) + ".</p>";
        TenantConfig.Warm(db, force: true);
        var sb = new StringBuilder(Style()).Append(Head(App.Translations.Tenancy.ColProvider, "URL", App.Translations.Tenancy.ColCheckedBy));
        foreach (var spec in Specs.Where(s => s.Route.Length > 0))
        {
            var key = TenantConfig.WebhookKeyOf(t.Id, spec.Code);
            var url = InboundAuth.UrlFor(spec.Route, t, key.Length > 0 && spec.KeyInUrl ? "••••" + key.Substring(Math.Max(0, key.Length - 4)) : null);
            var by = spec.KeyInUrl ? (key.Length > 0 ? App.Translations.Tenancy.ByKeyInUrl : App.Translations.Tenancy.ByNoKey) : App.Translations.Tenancy.BySignature;
            sb.Append("<tr><td>").Append(E(TitleOf(spec))).Append("</td><td><code>").Append(E(url)).Append("</code></td><td>").Append(E(by)).Append("</td></tr>");
        }
        sb.Append("<tr><td>").Append(E(App.Translations.Tenancy.WebsiteInquiryForm)).Append("</td><td><code>").Append(E((App.Urls.HomePage.Generate() ?? "").TrimEnd('/') + "/api/v1/customer/lead-form"))
          .Append("</code></td><td>").Append(E(App.Translations.Tenancy.ByInboundToken)).Append("</td></tr>");
        return sb.Append("</table></div>").ToString();
    }

    public static string ReadinessHtml(AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return "<p>" + E(App.Translations.Tenancy.HeadingNotMember) + ".</p>";
        TenantConfig.Warm(db, force: true);
        var checks = new List<(string What, bool Ok, string Note)>
        {
            (App.Translations.Tenancy.ChkMailer, TenantConfig.SmtpOf(t.Id).Enabled, TenantConfig.SmtpOf(t.Id).Source),
            (App.Translations.Tenancy.ChkAiKey, TenantConfig.AiGatewayOf(t.Id).Enabled, TenantConfig.AiGatewayOf(t.Id).Source),
            (App.Translations.Tenancy.ChkDealSeries, NumberSeriesService.Find(db, t, NumberSeriesService.Deal) != null, "NumberSeries DEAL"),
            (App.Translations.Tenancy.ChkMembers, db.TenantMembershipSet.Any(m => m.Tenant == t && m.Active && (m.Role == TenantRole.OWNER || m.Role == TenantRole.ADMIN)), App.Translations.Tenancy.ChkOwnerAdmin),
        };
        foreach (var spec in Specs.Where(s => s.KeyInUrl))
            checks.Add((Texts.Format(App.Translations.Tenancy.ChkWebhookKey, TitleOf(spec)), TenantConfig.WebhookKeyOf(t.Id, spec.Code).Length > 0, App.Translations.Tenancy.ChkOptional));
        if (Operator.Is(db, ctx))
        {
            checks.Add((App.Translations.Tenancy.ChkSecretsKey, TenantSecrets.HasKey, "Feature Tenancy.SecretsKey"));
            checks.Add((App.Translations.Tenancy.ChkOperatorTenant, Operator.TenantOf(db) != null, InstanceConfig.OperatorTenantCode));
        }
        var sb = new StringBuilder(Style()).Append(Head(App.Translations.Tenancy.ColCheck, "", App.Translations.Tenancy.ColDetail));
        foreach (var c in checks)
            sb.Append("<tr><td>").Append(E(c.What)).Append("</td><td style=\"color:").Append(c.Ok ? "#16a34a\">&#10003;" : "#dc2626\">&#10007;")
              .Append("</td><td>").Append(E(c.Note)).Append("</td></tr>");
        return sb.Append("</table></div>").ToString();
    }

    public static string CopyFeaturesToTenant(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        if (TenantContext.IsTechnical(ctx) == false) Operator.Require(db, ctx);
        if (tenant == null) throw new BusinessException(App.Translations.Tenancy.TenantCopyFeaturesInto);
        if (!TenantSecrets.HasKey)
            throw new BusinessException(App.Translations.Tenancy.SetFeatureTenancySecretskeyFirst);
        var done = new List<string>();
        void Copy(string code, bool enabled, Dictionary<string, string> options, Dictionary<string, string> secrets, string url = "")
        {
            var partner = PartnerOf(code);
            if (db.TenantModuleSet.Any(r => r.Tenant == tenant && r.Partner == partner)) return;
            var row = TenantConfig.Ensure(db, tenant, partner);
            TenantConfig.SetOptions(row, options);
            foreach (var kv in secrets.Where(kv => !string.IsNullOrEmpty(kv.Value))) TenantSecrets.Set(row, kv.Key, kv.Value);
            row.Url = url ?? "";
            row.Enabled = enabled;
            done.Add(code);
        }
        var mail = InstanceConfig.Emails();
        Copy(TenantConfig.Smtp, mail.Enabled, D(("server", mail.Server), ("port", mail.Port.ToString()), ("login", mail.Login), ("email", mail.Email), ("displayName", mail.DisplayName)), D(("password", mail.Password)));
        db.SaveChanges();
        TenantConfig.Invalidate();
        return done.Count == 0 ? Texts.Format(App.Translations.Tenancy.CopyNothing, tenant.Code) : Texts.Format(App.Translations.Tenancy.CopyDone, tenant.Code, string.Join(", ", done));
    }

    private static string TitleOf(PartnerSpec spec) => spec?.Title switch
    {
        "Application mailer (SMTP)" => App.Translations.Tenancy.PartnerMailer,
        "AI gateway key" => App.Translations.Tenancy.PartnerAiKey,
        "Odorik telephony" => App.Translations.Tenancy.PartnerOdorik,
        "Twilio telephony" => App.Translations.Tenancy.PartnerTwilio,
        "Microsoft 365 app" => App.Translations.Tenancy.PartnerMicrosoft,
        "Google app" => App.Translations.Tenancy.PartnerGoogle,
        "Zoom app" => App.Translations.Tenancy.PartnerZoom,
        "Meta lead ads" => App.Translations.Tenancy.PartnerMeta,
        "Company registries" => App.Translations.Tenancy.PartnerRegistries,
        _ => spec?.Title ?? "",
    };

    private static string Head(params string[] columns)
        => "<table class=\"jv-int\"><tr>" + string.Concat(columns.Select(c => "<th>" + E(c) + "</th>")) + "</tr>";

    private static Dictionary<string, string> Opt(params (string Key, string Value)[] values)
        => values.Where(v => v.Value != null).ToDictionary(v => v.Key, v => v.Value.Trim());

    private static Dictionary<string, string> D(params (string Key, string Value)[] values)
        => values.Where(v => !string.IsNullOrWhiteSpace(v.Value)).ToDictionary(v => v.Key, v => v.Value.Trim());

    internal static string E(string s) => System.Net.WebUtility.HtmlEncode(s ?? "");

    internal static string Style() => "<div class=\"jv-intwrap\"><style>.jv-int{border-collapse:collapse}.jv-int td,.jv-int th{padding:4px 10px;border-bottom:1px solid #e5e7eb;text-align:left;vertical-align:top}.jv-int code{font-size:12px;word-break:break-all}</style>";
}

public static class TenantSupport
{

    public static string GrantSupportAccess(AppDatabase db, IBusinessContext ctx, Tenant tenant, long hours, string reason)
    {
        Operator.Require(db, ctx);
        if (tenant == null) throw new BusinessException(App.Translations.Tenancy.ChooseTenant);
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessException(App.Translations.Tenancy.SayWhyCustomerSees);
        var me = TenantContext.AppUserOf(db, ctx) ?? throw new BusinessException(App.Translations.Tenancy.YourUserHasAppuserRow2);
        var until = DateTime.Now.AddHours(Math.Max(1, Math.Min(hours <= 0 ? 4 : hours, 72)));
        var m = TenantAdmin.SetMembership(db, me, tenant, TenantRole.ADMIN, true);
        m.ExpiresAt = until;
        m.Note = Texts.Format(App.Translations.Tenancy.SupportNote, $"{until:yyyy-MM-dd HH:mm}", reason.Trim());
        db.SaveChanges();
        App.Log.Warning($"TenantSupport: {me.Name} has support access to {tenant.Code} until {until:yyyy-MM-dd HH:mm} ({reason.Trim()}).");
        return Texts.Format(App.Translations.Tenancy.SupportAccess, tenant.Name, tenant.Code, $"{until:yyyy-MM-dd HH:mm}");
    }
}

public static class TenantInvites
{
    public const string Pending = "PENDING";
    public const string Joined = "JOINED";
    public const string Cancelled = "CANCELLED";

    public static int SeatsUsed(AppDatabase db, Tenant tenant)
    {
        if (tenant == null) return 0;
        return db.TenantMembershipSet.Count(m => m.Tenant == tenant && m.Active && m.ExpiresAt == null
            && (m.Role == TenantRole.OWNER || m.Role == TenantRole.ADMIN || m.Role == TenantRole.MEMBER));
    }

    public static long SeatLimit(AppDatabase db, Tenant tenant)
        => tenant == null ? 0 : db.TenantSubscriptionSet.Where(s => s.Tenant == tenant).Select(s => s.SeatLimit).FirstOrDefault();

    public static string Create(AppDatabase db, IBusinessContext ctx, string email, string name, TenantRole role, string claimProfile)
    {
        var t = TenantContext.RequireCurrent(db, ctx);
        Access.Require(ctx, db, Permission.MembersManage);
        email = (email ?? "").Trim().ToLowerInvariant();
        if (email.Length == 0 || !email.Contains("@")) throw new BusinessException(App.Translations.Tenancy.EnterPersonSEMail);
        var pending = db.TenantInviteSet.Count(i => i.Tenant == t && i.Status == Pending);
        var limit = SeatLimit(db, t);
        if (limit > 0 && SeatsUsed(db, t) + pending >= limit)
            throw new BusinessException(Texts.Format(App.Translations.Tenancy.AllSeatsTakenMembersPending, limit, t.Code));
        if (db.TenantInviteSet.Any(i => i.Tenant == t && i.Email == email && i.Status == Pending))
            throw new BusinessException(Texts.Format(App.Translations.Tenancy.InvitedAlready, email));
        db.TenantInviteSet.Add(new TenantInvite
        {
            Tenant = t,
            Email = email,
            Name = (name ?? "").Trim(),
            Role = role ?? TenantRole.MEMBER,
            ClaimProfile = (claimProfile ?? "").Trim(),
            Status = Pending,
            RequestedBy = TenantContext.AppUserOf(db, ctx),
            Note = "",
        });
        db.SaveChanges();
        return Texts.Format(App.Translations.Tenancy.Invited, email, t.Code);
    }

    public static int JoinPending(AppDatabase db)
    {
        var invites = db.TenantInviteSet.Where(i => i.Status == Pending).ToList();
        var joined = 0;
        foreach (var invite in invites)
        {
            var email = (invite.Email ?? "").ToLowerInvariant();
            var user = db.AppUserSet.ToList().FirstOrDefault(u => string.Equals((u.Email ?? "").Trim(), email, StringComparison.OrdinalIgnoreCase));
            if (user == null || invite.Tenant == null) continue;
            TenantAdmin.SetMembership(db, user, invite.Tenant, invite.Role ?? TenantRole.MEMBER, true);
            if (user.HomeTenant == null) user.HomeTenant = invite.Tenant;
            invite.Status = Joined;
            invite.JoinedUser = user;
            joined++;
        }
        if (joined > 0) db.SaveChanges();
        return joined;
    }
}

public static class TenantOnboarding
{

    public static string CreateTenant(AppDatabase db, IBusinessContext ctx, string code, string name, string plan, long seatLimit,
        string ownerEmail, string yaml, bool dryRun)
    {
        Operator.Require(db, ctx);
        var source = Operator.TenantOf(db);
        code = (code ?? "").Trim().ToUpperInvariant();
        if (code.Length < 3 || !code.All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
            throw new BusinessException(App.Translations.Tenancy.TenantCodeLettersDigitsGoes);
        if (dryRun)
        {
            if (string.IsNullOrWhiteSpace(yaml)) return App.Translations.Tenancy.NothingToCheck;
            var check = SettingsImportOrchestrator.Run(db, yaml, new SettingsImportOrchestrator.Options { DryRun = true, FileName = $"{code} onboarding", TargetTenant = db.TenantSet.FirstOrDefault(t => t.Code == code), NewTenant = true });
            return check.Message;
        }
        var tenant = TenantAdmin.UpsertTenant(db, code, name, out var created);
        db.SaveChanges();
        if (!db.TenantSubscriptionSet.Any(s => s.Tenant == tenant))
            db.TenantSubscriptionSet.Add(new TenantSubscription { Tenant = tenant, Plan = (plan ?? "").Trim(), Status = "ACTIVE", SeatLimit = seatLimit, Note = "" });
        NumberSeriesService.EnsureDefaults(db, tenant, code.Substring(0, Math.Min(3, code.Length)));
        db.SaveChanges();
        var lines = new List<string> { Texts.Format(created ? App.Translations.Tenancy.TenantCreated : App.Translations.Tenancy.TenantUpdated, code) };
        if (created)
            TenantAdmin.CopyDefaults(db, source, tenant);
        if (!string.IsNullOrWhiteSpace(yaml))
        {
            var r = SettingsImportOrchestrator.Run(db, yaml, new SettingsImportOrchestrator.Options
            {
                FileName = $"{code} onboarding",
                TargetTenant = tenant,
                AllowTenantSections = false,
                ManageSharedCatalog = false,
            });
            lines.Add(r.Message);
        }
        if (!string.IsNullOrWhiteSpace(ownerEmail))
        {
            var email = ownerEmail.Trim().ToLowerInvariant();
            if (!db.TenantInviteSet.Any(i => i.Tenant == tenant && i.Email == email && i.Status == TenantInvites.Pending))
                db.TenantInviteSet.Add(new TenantInvite { Tenant = tenant, Email = email, Name = "", Role = TenantRole.OWNER, ClaimProfile = "User", Status = TenantInvites.Pending, Note = "onboarding" });
            db.SaveChanges();
            lines.Add(Texts.Format(App.Translations.Tenancy.OwnerInvited, email));
        }
        lines.Add(App.Translations.Tenancy.OnboardingNext);
        return string.Join("\n", lines);
    }
}

public static class TenantUsageMeter
{

    public static int UpdateMonth(AppDatabase db, DateTime? when = null)
    {
        var day = when ?? DateTime.Today;
        var from = new DateTime(day.Year, day.Month, 1);
        var to = from.AddMonths(1);
        var month = from.ToString("yyyy-MM");
        var count = 0;
        foreach (var t in db.TenantSet.Where(x => x.Active).ToList())
        {
            var row = db.TenantUsageSet.FirstOrDefault(u => u.Tenant == t && u.Month == month)
                ?? db.TenantUsageSet.Add(new TenantUsage { Tenant = t, Month = month });
            var usage = db.AiUsageSet.Where(u => u.Tenant == t && u.DateCreated >= from && u.DateCreated < to);
            row.Seats = TenantInvites.SeatsUsed(db, t);
            row.AiCalls = usage.Count();
            row.AiCostUsd = usage.Select(u => u.CostUsd).ToList().Sum();
            row.ResearchRuns = db.ResearchReportSet.Count(r => r.Tenant == t && r.DateCreated >= from && r.DateCreated < to);
            row.MailsSent = db.MailQueueSet.Count(m => m.Tenant == t && m.MailQueueState == MailQueueState.SENT && m.DateCreated >= from && m.DateCreated < to);
            row.LeadsCreated = db.DealSet.Count(d => d.Tenant == t && d.DateCreated >= from && d.DateCreated < to);
            row.DealsCreated = db.DealSet.Count(d => d.Tenant == t && d.QualifiedAt >= from && d.QualifiedAt < to);
            row.UpdatedAt = DateTime.Now;
            count++;
        }
        db.SaveChanges();
        return count;
    }
}
