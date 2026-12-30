namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

public static class ModuleCatalog
{
    public enum Level { On, Missing, Off }

    public sealed class State
    {
        public Level Level;
        public string Sentence = "";
    }

    public sealed class Spec
    {
        public string Code = "";
        public string Group = "";
        public Func<string> Title = () => "";
        public Func<AppDatabase, Tenant, State> Read = (db, t) => new State { Level = Level.Off };
    }



    public static readonly Spec[] All =
    {

        new Spec { Code = TenantConfig.AiGateway, Group = "AI", Title = () => "AI", Read = AiState },
        new Spec { Code = TenantConfig.Research, Group = "AI", Title = () => "Company research", Read = (db, t) => Row(t, TenantConfig.Research, false, r => r.Enabled ? On("Limits set by the company or the defaults.") : null) },
        new Spec { Code = TenantConfig.Leads, Group = "Sales", Title = () => "Inquiries", Read = LeadsState },
        new Spec { Code = "ORDERS", Group = "Sales", Title = () => "Orders", Read = (db, t) => t != null && t.OrdersEnabled ? On("Orders of won deals, reading them by AI, Sales from orders." + (t.RetentionEnabled ? " " + App.Translations.Retention.CardSentence : "")) : Off() },
        new Spec { Code = "MACHINES", Group = "Sales", Title = () => "Delivered units and service", Read = (db, t) => t != null && t.MachinesEnabled ? On("Delivered units of customers and their service.") : Off() },
        new Spec { Code = TenantConfig.Telephony, Group = "Communication", Title = () => "Telephony", Read = TelephonyState },
        new Spec { Code = TenantConfig.Smtp, Group = "Communication", Title = () => "Mail", Read = MailState },
        new Spec { Code = TenantConfig.Fireflies, Group = "Communication", Title = () => "Meeting recordings (Fireflies)", Read = (db, t) => Row(t, TenantConfig.Fireflies, false, r => r.Enabled ? (r.Secret("webhookKey").Length > 0 ? On("Webhook address set; tokens are in the users' profiles.") : Missing("Missing the webhook key (New webhook key).")) : null) },
        new Spec { Code = TenantConfig.Microsoft, Group = "Calendar", Title = () => "Microsoft 365", Read = (db, t) => OAuthState(db, t, TenantConfig.Microsoft, true) },
        new Spec { Code = TenantConfig.Google, Group = "Calendar", Title = () => "Google Workspace", Read = (db, t) => OAuthState(db, t, TenantConfig.Google, false) },
        new Spec { Code = TenantConfig.Zoom, Group = "Calendar", Title = () => "Zoom", Read = (db, t) => OAuthState(db, t, TenantConfig.Zoom, false) },

        new Spec { Code = BookingSettings.ModuleCode, Group = "Calendar", Title = () => "Booking of meetings", Read = (db, t) => Row(t, BookingSettings.ModuleCode, false, r => r.Enabled ? On("Public booking pages of people and products; set in the profiles and in Settings › Booking of meetings.") : null) },
        new Spec { Code = "FLOWERP", Group = "Systems", Title = () => "FlowERP", Read = (db, t) => SystemState(db, t, "FLOWERP") },
        new Spec { Code = "FAKTAPP", Group = "Systems", Title = () => "FaktApp", Read = (db, t) => SystemState(db, t, "FAKTAPP") },
        new Spec { Code = "MAKEJ", Group = "Systems", Title = () => "Makej", Read = (db, t) => SystemState(db, t, "MAKEJ") },
        new Spec { Code = TenantConfig.Reports, Group = "Data", Title = () => "Reports", Read = ReportsState },
        new Spec { Code = "API", Group = "Data", Title = () => "API for other systems", Read = ApiState },
        new Spec { Code = TenantConfig.Registries, Group = "Data", Title = () => "Company registries", Read = RegistriesState },
    };

    public static string GroupTitle(string group) => group switch
    {
        "AI" => "AI",
        "Sales" => "Sales",
        "Communication" => "Communication",
        "Calendar" => "Calendar and meetings",
        "Systems" => "Our systems",
        "Data" => "Data and access",
        _ => group,
    };

    public static Spec Find(string code) => All.FirstOrDefault(s => s.Code == (code ?? "").Trim().ToUpperInvariant());

    public static State StateOf(AppDatabase db, Tenant tenant, Spec spec)
    {
        try { return spec.Read(db, tenant) ?? Off(); }
        catch (Exception ex) { return Missing("Settings could not be read: " + ex.Message); }
    }

    public static bool IsOn(AppDatabase db, IBusinessContext ctx, string code)
    {
        try
        {
            var spec = Find(code);
            var tenant = TenantContext.Current(db, ctx);
            return spec != null && StateOf(db, tenant, spec).Level != Level.Off;
        }
        catch (Exception) { return true; }
    }

    public static bool IsOnFor(AppDatabase db, Tenant tenant, string code)
    {
        try
        {
            var spec = Find(code);
            return spec != null && tenant != null && StateOf(db, tenant, spec).Level != Level.Off;
        }
        catch (Exception) { return false; }
    }

    static State On(string s) => new State { Level = Level.On, Sentence = s };
    static State Missing(string s) => new State { Level = Level.Missing, Sentence = s };
    static State Off(string s = null) => new State { Level = Level.Off, Sentence = s ?? "Off." };

    static State Row(Tenant t, string code, bool onWithoutRow, Func<TenantConfig.Row, State> read)
    {
        var row = TenantConfig.RowOf(t?.Id, code);
        if (!row.Exists) return onWithoutRow ? On("On (default).") : Off();
        if (!row.Enabled) return Off();
        return read(row) ?? Off();
    }

    static State AiState(AppDatabase db, Tenant t)
    {
        var s = TenantConfig.AiGatewayOf(t?.Id);
        if (s.Enabled) return On("The company's key of the AI gateway is set.");

        return Missing("Missing the key of the AI gateway: summaries, AI steps and order reading do not run.");
    }

    static State LeadsState(AppDatabase db, Tenant t)
    {
        var row = TenantConfig.RowOf(t?.Id, TenantConfig.Leads);
        if (row.Exists && !row.Enabled) return Off();
        var sources = new[] { TenantConfig.Meta, TenantConfig.Konverzky, TenantConfig.CalCom }
            .Where(c => TenantConfig.RowOf(t?.Id, c).Enabled).ToList();
        return On(sources.Count == 0
            ? "Inquiries by hand and import; no inquiry source connected."
            : "Inquiry sources: " + string.Join(", ", sources.Select(SourceName)));
    }

    static string SourceName(string code) => code == TenantConfig.Meta ? "Meta" : code == TenantConfig.Konverzky ? "Konverzky" : "cal.com";

    static State TelephonyState(AppDatabase db, Tenant t)
    {
        var row = TenantConfig.RowOf(t?.Id, TenantConfig.Telephony);
        if (row.Exists && !row.Enabled) return Off();
        var odorik = TenantConfig.OdorikOf(t?.Id);
        var twilio = TenantConfig.TwilioOf(t?.Id);
        if (odorik.Enabled) return On("Odorik, login set.");
        if (twilio.Enabled) return On("Twilio, account set.");
        return Missing("No provider: set Odorik or Twilio (calls from the application and recordings).");
    }

    static State MailState(AppDatabase db, Tenant t)
    {
        var row = TenantConfig.RowOf(t?.Id, TenantConfig.Smtp);
        var boxes = db == null || t == null ? 0 : db.MailboxSet.Count(m => m.Tenant == t);
        var sender = row.Exists && row.Enabled && row.Opt("server").Length > 0;
        if (boxes == 0 && !sender) return Off("No mailbox: no e-mail goes to customers.");
        if (row.Exists && row.Enabled && row.Opt("server").Length > 0 && row.Secret("password").Length == 0)
            return Missing("The sender of notifications misses the password.");
        var parts = new List<string> { Texts.Format("Mailboxes: {0}", boxes) };
        if (row.Flag("userMailboxes", false)) parts.Add("users' own allowed");
        if (sender) parts.Add(Texts.Format("notifications from {0}", row.Opt("email", row.Opt("login"))));
        return On(string.Join("; ", parts) + ".");
    }

    static State OAuthState(AppDatabase db, Tenant t, string code, bool needsAzureTenant)
    {
        var row = TenantConfig.RowOf(t?.Id, code);
        if (!row.Exists || !row.Enabled) return Off();
        var missing = new List<string>();
        if (needsAzureTenant && row.Opt("azureTenantId").Length == 0) missing.Add("Azure tenant");
        if (row.Opt("clientId").Length == 0) missing.Add("Client ID");
        if (row.Secret("clientSecret").Length == 0) missing.Add("Client secret");
        if (missing.Count > 0) return Missing("Missing: " + string.Join(", ", missing) + ".");
        var connected = db == null || t == null ? 0 : Connected(db, t, code);
        return On(Texts.Format("App set; users connected: {0}.", connected));
    }

    static int Connected(AppDatabase db, Tenant t, string code)
    {
        var users = db.TenantMembershipSet.Where(m => m.Tenant == t && m.Active).Select(m => m.User).ToList().Where(u => u != null).ToList();
        if (code == TenantConfig.Microsoft) return users.Count(u => !string.IsNullOrWhiteSpace(u.MicrosoftRefreshToken));
        if (code == TenantConfig.Google) return users.Count(u => !string.IsNullOrWhiteSpace(u.GoogleRefreshToken));
        if (code == TenantConfig.Zoom) return users.Count(u => !string.IsNullOrWhiteSpace(u.ZoomRefreshToken));
        return 0;
    }

    public static bool IsSystem(string code) => code == "FLOWERP" || code == "FAKTAPP" || code == "MAKEJ";

    public static List<ErpTarget> ConnectionsOf(AppDatabase db, Tenant t, string adapter)
    {
        if (db == null || t == null) return new List<ErpTarget>();
        return db.ErpTargetSet.Where(x => x.Tenant == t).ToList()
            .Where(x => string.Equals((x.Adapter ?? "").Trim(), adapter, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    static State SystemState(AppDatabase db, Tenant t, string adapter)
    {
        var targets = ConnectionsOf(db, t, adapter).Where(x => x.Enabled).ToList();
        if (targets.Count == 0)
        {

            var legacy = TenantConfig.RowOf(t?.Id, adapter);
            return legacy.Exists && legacy.Enabled
                ? On("Connected the older way (module row); add a connection to edit it here.")
                : Off();
        }
        var incomplete = targets.Where(x => string.IsNullOrWhiteSpace(x.Url) || string.IsNullOrWhiteSpace(x.ApiKey)).Select(x => x.Name).ToList();
        if (incomplete.Count > 0) return Missing("Missing the address or the API key: " + string.Join(", ", incomplete) + ".");
        return On(string.Join(", ", targets.Select(x => x.Name)));
    }

    static State ApiState(AppDatabase db, Tenant t)
    {
        if (db == null || t == null) return Off();
        var active = db.ApiTokenSet.Count(x => x.Tenant == t && x.Active);
        return active == 0
            ? Off("No token: no other system reads or writes the company's data.")
            : On(Texts.Format("Active tokens: {0}.", active));
    }

    static State RegistriesState(AppDatabase db, Tenant t)
    {
        var row = TenantConfig.RowOf(t?.Id, TenantConfig.Registries);
        if (row.Exists && !row.Enabled) return Off();
        var keyed = new List<string>();
        if (row.Secret("openRegisterApiKey").Length > 0) keyed.Add("OpenRegister (DE)");
        if (row.Secret("companiesHouseApiKey").Length > 0) keyed.Add("Companies House (GB)");
        return On("ARES and RPO without setup" + (keyed.Count > 0 ? "; " + string.Join(", ", keyed) : "; DE and GB need keys."));
    }

    public static readonly (string Option, string En, string Cs)[] ReportItems =
    {
        ("salesResults", "Sales results", "Sales results"),
        ("pipelinePlan", "Pipeline and plan", "Pipeline and plan"),
        ("partnerSales", "Sales from orders", "Sales from orders"),
        ("aiCosts", "AI costs", "AI costs"),
    };

    public const string LegacySalesReport = "salesReport";

    public static bool ReportOn(TenantConfig.Row row, string option)
    {
        var legacy = option == "salesResults" || option == "pipelinePlan" ? row.Flag(LegacySalesReport, true) : true;
        return row.Flag(option, legacy);
    }

    public static bool ReportFlag(AppDatabase db, IBusinessContext ctx, string option)
    {
        try { return ReportOn(CurrentRow(db, ctx, Module.REPORTS), option); } catch (Exception) { return true; }
    }

    static State ReportsState(AppDatabase db, Tenant t)
    {
        var row = TenantConfig.RowOf(t?.Id, TenantConfig.Reports);
        if (row.Exists && !row.Enabled) return Off();
        var hidden = row.Exists ? ReportItems.Where(i => !ReportOn(row, i.Option)).Select(i => i.En).ToList() : new List<string>();
        return On(hidden.Count == 0 ? "Every report in the menu." : "Hidden: " + string.Join(", ", hidden) + ".");
    }

    public static bool ShowsReport(AppDatabase db, IBusinessContext ctx, string option)
    {
        try
        {
            var tenant = TenantContext.Current(db, ctx);
            var row = TenantConfig.RowOf(db, tenant, TenantConfig.Reports);
            if (!row.Exists) return true;
            return row.Enabled && ReportOn(row, option);
        }
        catch (Exception) { return true; }
    }

    static string E(string s) => WebUtility.HtmlEncode(s ?? "");

    public static string CardsHtml(AppDatabase db, IBusinessContext ctx) => CardsHtml(db, ctx, false);

    public static string CardsHtml(AppDatabase db, IBusinessContext ctx, bool ai)
    {
        var tenant = TenantContext.Current(db, ctx);
        if (tenant == null) return "<p>" + E(App.Translations.Tenancy.HeadingNotMember) + ".</p>";
        TenantConfig.Warm(db, force: true);
        var sb = new StringBuilder("<div class=\"md\">");
        foreach (var group in All.Where(x => (x.Group == "AI") == ai).GroupBy(x => x.Group))
        {
            if (!ai) sb.Append("<h3 class=\"md-g\">").Append(E(GroupTitle(group.Key))).Append("</h3>");
            sb.Append("<div class=\"md-grid\">");
            foreach (var spec in group)
            {
                var st = StateOf(db, tenant, spec);
                var cls = st.Level == Level.On ? "on" : st.Level == Level.Missing ? "miss" : "off";
                var label = st.Level == Level.On ? "On" : st.Level == Level.Missing ? "Needs setup" : "Off";
                sb.Append("<a class=\"md-c ").Append(cls).Append("\" href=\"").Append(E(DetailUrl(spec.Code))).Append("\">")
                  .Append("<b>").Append(E(spec.Title())).Append("</b>")
                  .Append("<span class=\"md-s\">").Append(E(label)).Append("</span>")
                  .Append("<span class=\"md-t\">").Append(E(CardSentence(spec, st))).Append("</span></a>");
            }
            sb.Append("</div>");
        }
        return sb.Append("</div>").ToString();
    }

    public static bool UserMailboxesOn(AppDatabase db, IBusinessContext ctx)
    {
        try { return TenantConfig.RowOf(db, TenantContext.Current(db, ctx), TenantConfig.Smtp).Flag("userMailboxes", false); }
        catch (Exception) { return false; }
    }

    public static string TitleOf(Module module) => module == null ? "" : (Find(module.Code)?.Title() ?? module.Name);

    public static bool IsSwitchOnly(Module module) => module != null && module.Code == "MACHINES";

    public static string CardLabel(AppDatabase db, IBusinessContext ctx, string code)
    {
        var entry = Module.AllEntries.ToList().FirstOrDefault(m => m.Code == code);
        var on = entry != null && EnabledOf(db, ctx, entry);
        return (entry?.Name ?? code) + " · " + (on ? "on" : "off") + " ›";
    }

    static string CardSentence(Spec spec, State st)
    {
        var sentence = (st.Sentence ?? "").Trim();
        if (st.Level != Level.Off || (sentence.Length > 0 && sentence != "Off.")) return sentence;
        var summary = Summary(Module.AllEntries.ToList().FirstOrDefault(m => m.Code == spec.Code));
        var cut = summary.IndexOf(". ", StringComparison.Ordinal);
        return cut > 0 ? summary.Substring(0, cut + 1) : summary;
    }

    public static string DetailUrl(string code)
    {
        string page;
        try { page = App.Urls.Pages.ConfigureIntegration.Generate(); }
        catch (Exception) { page = "/app/configure-integration"; }

        var entry = Module.AllEntries.ToList().FirstOrDefault(m => m.Code == code);
        var value = entry != null ? entry.Id.ToString() : code;
        return page + (page.Contains("?") ? "&" : "?") + "Partner=" + Uri.EscapeDataString(value) + "&displayAsModal=True";
    }

    public static string Css() => ThemeCss.Apply(@"
.md{display:flex;flex-direction:column;gap:6px}
.md-g{margin:26px 0 8px;padding-bottom:6px;border-bottom:1px solid #dfe5e3;font-size:13px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;color:#55626a}
.md-g:first-child{margin-top:4px}
.md-grid{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:12px}
@media (max-width:900px){.md-grid{grid-template-columns:repeat(2,minmax(0,1fr))}}
@media (max-width:560px){.md-grid{grid-template-columns:minmax(0,1fr)}}
.md-c{display:flex;flex-direction:column;gap:3px;border:1px solid #dfe5e3;border-radius:10px;padding:12px 14px;min-height:104px;box-sizing:border-box;background:#ffffff;color:#131b1f;text-decoration:none}
.md-c:hover{border-color:#c98418}
.md-c.on{background:#dcf1e4;border-color:#9fd3b4}
.md-c.miss{background:#fde8bf;border-color:#e9a23b}
.md-c b{font-size:14px;line-height:20px}
.md-s{font-size:12px;font-weight:600;color:#55626a}
.md-c.on .md-s{color:#1e6b4f}
.md-c.miss .md-s{color:#8a4b08}
.md-t{font-size:12px;line-height:16px;color:#55626a}
");

    static TenantConfig.Row CurrentRow(AppDatabase db, IBusinessContext ctx, Module module)
    {
        if (module == null) return new TenantConfig.Row();
        var tenant = TenantContext.Current(db, ctx);
        return TenantConfig.RowOf(db, tenant, module.Code);
    }

    public static string Opt(AppDatabase db, IBusinessContext ctx, Module module, string name)
    {
        try { return CurrentRow(db, ctx, module).Opt(name); } catch (Exception) { return ""; }
    }

    public static long Number(AppDatabase db, IBusinessContext ctx, Module module, string name)
        => long.TryParse(Opt(db, ctx, module, name), out var v) ? v : 0;

    public static long NumberOr(AppDatabase db, IBusinessContext ctx, Module module, string name, long recommended)
    {
        var v = Number(db, ctx, module, name);
        return v > 0 ? v : recommended;
    }

    public static bool Flag(AppDatabase db, IBusinessContext ctx, Module module, string name, bool fallback)
    {
        try { return CurrentRow(db, ctx, module).Flag(name, fallback); } catch (Exception) { return fallback; }
    }

    public static bool EnabledOf(AppDatabase db, IBusinessContext ctx, Module module)
    {
        if (module == null) return false;
        try
        {
            var tenant = TenantContext.Current(db, ctx);
            if (module.Code == "ORDERS") return tenant != null && tenant.OrdersEnabled;
            if (module.Code == "MACHINES") return tenant != null && tenant.MachinesEnabled;
            if (module.Code == "ERP") return ModulesUi.HasErp(db, ctx);
            if (IsSystem(module.Code)) return ConnectionsOf(db, tenant, module.Code).Any(x => x.Enabled) || TenantConfig.RowOf(db, tenant, module.Code).Enabled;
            if (module.Code == "API") return db.ApiTokenSet.Any(x => x.Tenant == tenant && x.Active);
            if (module.Code == TenantConfig.Smtp) return StateOf(db, tenant, Find(TenantConfig.Smtp)).Level != Level.Off;
            var row = TenantConfig.RowOf(db, tenant, module.Code);
            if (!row.Exists) return module.Code == TenantConfig.Leads || module.Code == TenantConfig.Telephony || module.Code == TenantConfig.Reports;
            return row.Enabled;
        }
        catch (Exception) { return false; }
    }

    public static string SecretsSummary(AppDatabase db, IBusinessContext ctx, Module module)
    {
        var spec = TenantIntegrationAdmin.Specs.FirstOrDefault(x => x.Code == module?.Code);
        if (spec == null || spec.Secrets.Length == 0) return "";
        var row = CurrentRow(db, ctx, module);
        return "Stored secrets: "
            + string.Join(", ", spec.Secrets.Select(x => SecretName(x) + " – " + (row.Secret(x).Length > 0 ? "set" : "missing")));
    }

    static string SecretName(string key) => key switch
    {
        "password" => "Password",
        "apiKey" => "API key",
        "authToken" => "Auth token",
        "tokenSecret" => "API key secret",
        "webhookSecret" => "Callback key",
        "signatureAuthToken" => "Signature token",
        "clientSecret" => "Client secret",
        "appSecret" => "App secret",
        "verifyToken" => "Verify token",
        "secret" => "Signing secret",
        "webhookKey" => "Webhook key",
        "openRegisterApiKey" => "OpenRegister key",
        "companiesHouseApiKey" => "Companies House key",
        _ => key,
    };

    static State DetailState(AppDatabase db, IBusinessContext ctx, Module module)
    {
        if (module == null) return null;
        TenantConfig.Warm(db);
        var spec = Find(module.Code);
        if (spec != null) return StateOf(db, TenantContext.Current(db, ctx), spec);
        return EnabledOf(db, ctx, module) ? On("") : Off("");
    }

    public static bool StateIs(AppDatabase db, IBusinessContext ctx, Module module, Level level)
    {
        var st = DetailState(db, ctx, module);
        return st != null && st.Level == level;
    }

    public static string MissingToSwitchOn(AppDatabase db, IBusinessContext ctx, Module module)
    {
        if (module == null) return "";
        TenantConfig.Warm(db, force: true);
        var tenant = TenantContext.Current(db, ctx);
        var spec = Find(module.Code);
        if (spec != null)
        {
            var st = StateOf(db, tenant, spec);
            return st.Level == Level.Missing ? st.Sentence : "";
        }
        var row = TenantConfig.RowOf(db, tenant, module.Code);
        switch (module.Code)
        {
            case "ODORIK": return TenantConfig.OdorikOf(tenant?.Id).Enabled && row.Secret("password").Length > 0 ? "" : "Missing the API login or password.";
            case "TWILIO": return TenantConfig.TwilioOf(tenant?.Id).Enabled && row.Secret("authToken").Length > 0 ? "" : "Missing the Account SID or the Auth token.";
            case "META": return row.Secret("appSecret").Length > 0 && row.Secret("verifyToken").Length > 0 ? "" : "Missing the App secret or the verify token.";
            case "KONVERZKY": case "CALCOM": return row.Secret("secret").Length > 0 ? "" : "Missing the signing secret.";
            default: return "";
        }
    }

    public static bool HasSwitch(Module module) => module != null && module.Code != TenantConfig.Smtp && module.Code != "API";

    public static string StateSentence(AppDatabase db, IBusinessContext ctx, Module module)
    {
        var st = DetailState(db, ctx, module);
        var sentence = (st?.Sentence ?? "").Trim();
        return sentence == "Off." ? "" : sentence;
    }

    public static string InfoText(AppDatabase db, IBusinessContext ctx, Module module)
    {
        var parts = new List<string>();
        var summary = Summary(module);
        if (summary != "") parts.Add(summary);
        var guide = Guide(module);
        if (guide != "") parts.Add(guide);
        return string.Join("\n\n", parts);
    }

    public static string AdminConsentUrl(AppDatabase db, IBusinessContext ctx)
    {
        var row = CurrentRow(db, ctx, Module.MICROSOFT);
        var tenantId = row.Opt("azureTenantId");
        var clientId = row.Opt("clientId");
        if (tenantId.Length == 0 || clientId.Length == 0) return "";
        return "https://login.microsoftonline.com/" + Uri.EscapeDataString(tenantId) + "/adminconsent?client_id=" + Uri.EscapeDataString(clientId);
    }

    public static string RedirectAddress(string code)
    {
        try
        {
            if (code == TenantConfig.Microsoft) return MicrosoftOAuthService.RedirectUri();
            if (code == TenantConfig.Google) return GoogleOAuthService.RedirectUri();
            if (code == TenantConfig.Zoom) return ZoomOAuthService.RedirectUri();
        }
        catch (Exception) { }
        return "";
    }

    public static string Summary(Module module)
    {
        switch (module?.Code ?? "")
        {
            case "AIGATEWAY": return "Summaries of calls and meetings, AI steps of the process, reading orders and researching companies. It runs through your configured AI gateway on your company's key.";
            case "RESEARCH": return "On request the AI researches the web of a company and writes down what the company does and what matters for the deal. Every research costs AI calls, so limits guard it.";
            case "LEADS": return "The menu Inquiries: incoming inquiries and their qualification into the sales process. An inquiry is a deal before the first stage; inquiries come by hand, by import or from a connected source.";
            case "ORDERS": return "The menu Orders, orders on a won deal, reading orders by AI, the report Sales from orders and the partner's numbers on a company.";
            case "MACHINES": return "The menu Delivered units, the tab Delivered units on a company and a deal, and the service of the units.";
            case "REPORTS": return "Which reports the menu shows. Who may see a report still follows the roles.";
            case "TELEPHONY": return "Calls from the application in one click, recordings of the calls, their transcripts and AI summaries.";
            case "ODORIK": return "Czech VoIP operator: calls from the application and recordings of the calls.";
            case "TWILIO": return "International telephony: calls from the browser and recordings of the calls.";
            case "SMTP": return "E-mails to customers go from the mailboxes of the company or of the users, and the replies come back to the deal. Without a mailbox no e-mail goes to a customer.";
            case "MICROSOFT": return "Calendar and mail of Microsoft 365: meetings from Closeveo appear in Outlook with an invitation, and changes in the calendar come back.";
            case "GOOGLE": return "Google Calendar: meetings from Closeveo appear in it with an invitation, and changes in the calendar come back.";
            case "ZOOM": return "Zoom meetings: a new online meeting gets its Zoom link by itself.";
            case "BOOKING": return "Public booking of meetings: a customer picks a free time on the page of a person or a product, and the meeting lands in Closeveo on a new inquiry or on the open deal of a known contact.";
            case "FIREFLIES": return "Recordings of online meetings from Fireflies: the transcript and its AI summary are saved to the activity.";
            case "META": return "Inquiries from the forms of ads on Facebook and Instagram come to Closeveo by themselves.";
            case "KONVERZKY": return "Inquiries from Konverzky come to Closeveo by themselves.";
            case "CALCOM": return "Meetings booked through cal.com are written to Closeveo.";
            case "FLOWERP": return "Send a won deal to FlowERP with the button Send to ERP: the customer, the services, the price lists and the orders are created. Changes of what Closeveo sent come back: company and contact details, prices, states of the orders and invoices.";
            case "FAKTAPP": return "Invoicing without an ERP: with a button on a won deal you issue a one-off invoice or start recurring invoicing; FaktApp numbers the invoice and sends it to the customer. The payment state comes back.";
            case "MAKEJ": return "Hands a job over to Makej: a process step creates the customer's application in Makej (a sale without an ERP), or a developer's project. The solved or cancelled project comes back with the link to the demo and the hours.";
            case "API": return "Other systems read and write the company's data (deals, contacts, activities) through the API, each with its own token.";
            case "REGISTRIES": return "Company details filled in by the registration number from the registries: ARES (CZ), RPO (SK), OpenRegister (DE), Companies House (GB).";
            default: return "";
        }
    }

    public static string Guide(Module module)
    {
        var code = module?.Code ?? "";
        var redirect = RedirectAddress(code);
        switch (code)
        {
            case "AIGATEWAY": return "1. Request an API key from your gateway administrator.\n2. Paste it into **API key** and save.";
            case "RESEARCH": return "1. Check the limits: how many researches a day the company runs and how big one may be (how often the AI searches, how many pages it reads, how long it runs). The filled-in values are the recommended ones.\n2. Save and switch on. Needs the AI module.";
            case "LEADS": return "1. In **Inquiry sources** say which product an inquiry belongs to and who gets it.\n2. Connect a source in **Connected sources**: open it and follow its guide.";
            case "REPORTS": return "1. Untick the reports the menu should not show.\n2. Save.";
            case "TELEPHONY": return "1. Open the provider, **Odorik** or **Twilio**, fill in its login and switch it on.\n2. Each user sets their line in their profile, or the administrator in **Users**.";
            case "ODORIK": return "1. In Odorik (www.odorik.cz) find the API login and password.\n2. Fill them in and save.\n3. Click **New webhook key** and set the address in Odorik as the address for recordings.";
            case "TWILIO": return "1. In the Twilio console copy the Account SID and the Auth token and create an API key (Token SID and secret).\n2. Fill them in and save.";
            case "SMTP": return "1. Add a mailbox (**New mailbox**): a shared one (its owner answers for it, e.g. the person who writes the offers) or a user's personal mailbox.\n2. Tick **Users' own mailboxes** if users add their own in the profile.\n3. **Sender of system notifications** is optional.";
            case "MICROSOFT": return "1. In Microsoft Entra (portal.azure.com) register an app: App registrations › New registration.\n2. Web redirect address: " + redirect + "\n3. Certificates & secrets › New client secret; copy its value.\n4. Fill in the Azure tenant (Directory ID), the Client ID and the secret, save.\n5. Click **Grant admin consent**.";
            case "GOOGLE": return "1. In Google Cloud Console create a project and an OAuth client (Web application), consent screen **Internal**.\n2. Authorized redirect URI: " + redirect + "\n3. Enable the Google Calendar API, fill in the Client ID and the secret, save.\n4. Each user connects their calendar in the profile.";
            case "ZOOM": return "1. In the Zoom App Marketplace create a General app (user-managed).\n2. Redirect URL for OAuth: " + redirect + "\n3. Fill in the Client ID and the secret, save.\n4. Each user connects Zoom in the profile.";
            case "BOOKING": return "1. Switch the module on.\n2. Each person sets a booking address and the hours they accept meetings in the profile, tab **Booking of meetings**.\n3. Meeting types (length, notice, limits) and the list of bookings are in **Settings › Booking of meetings**; the booking address of a product is on the product.\n4. Addresses the booking may return a visitor to are set on the company.";
            case "FIREFLIES": return "1. Click **New webhook key** and enter the address in Fireflies › Developer settings › Webhook.\n2. Each user saves their Fireflies API key in the profile.";
            case "META": return "1. In Meta for Developers open your app, copy the App secret and choose a verify token.\n2. Fill them in with the ids of your pages and save.\n3. Click **New webhook key** and set the address as the leadgen webhook of the app.";
            case "KONVERZKY": case "CALCOM": return "1. Fill in the signing secret the service shows for webhooks and save.\n2. Click **New webhook key** and enter the address in the service.";
            case "FLOWERP": return "1. In FlowERP find the address of the instance and issue an API key.\n2. **New connection**: Name, Code (one word, e.g. FLOWERP) and the address of the instance. Save.\n3. On the connection's page fill in the API key and the default unit of measure (it must exist in FlowERP).\n4. Send the first deal by hand. Then you may switch on Automatic export on win and Sync from ERP (changes read every 5 minutes).\n5. For the button Send to Closeveo in FlowERP issue a token in the card **API** and enter it in FlowERP with the address of Closeveo and the code of the company.";
            case "FAKTAPP": return "1. In FaktApp find the API address and the key of the accounting unit.\n2. **New connection**: Name, Code (e.g. FAKTAPP) and the address. Save.\n3. On the connection's page fill in the API key and the default VAT rate (it applies to every invoice line), or the due days (else 14) and the unit of measure.\n4. Click **New webhook key** and in FaktApp set the invoice webhook to " + global::Closeveo.OAuthState.InstanceBaseUrl() + "/api/v1/faktapp/invoice with that key. Without it the payment state does not come back.\n5. If the company uses FlowERP too, set the connection FaktApp on the products invoiced through FaktApp.";
            case "MAKEJ": return "1. In Makej: Settings › Integrations › Issue an API token (type Partner).\n2. **New connection**: Code MAKEJ and the address of the Makej instance; on its page the API key = the token from Makej.\n3. In the card **API** issue a token for Makej. In Makej create the integration Closeveo with the address of Closeveo and that token.\n4. Add the API call step erp://MAKEJ/application.create or erp://MAKEJ/project.create to the product's process and set Delivered in = Makej on the product.\n5. The assignee needs a user with the same e-mail in Makej.";
            case "API": return "1. **Issue API token** and name the system that uses it.\n2. Copy the token at once, it shows only once.\n3. Revoke a token you no longer use.";
            case "REGISTRIES": return "1. ARES and RPO work without any setup.\n2. For Germany fill in the OpenRegister key, for Great Britain the Companies House key.";
            default: return "";
        }
    }

    public sealed class Check
    {
        public Level Level;
        public string Title = "";
        public string Detail = "";
        public string Where = "";
        public string ModuleCode = "";
        public bool Blocking;
    }

    public static List<Check> Readiness(AppDatabase db, Tenant t)
    {
        var list = new List<Check>();
        if (db == null || t == null) return list;

        var ai = StateOf(db, t, Find(TenantConfig.AiGateway));
        list.Add(new Check { Level = ai.Level == Level.On ? Level.On : Level.Missing, Blocking = ai.Level != Level.On, Title = "AI key", Detail = ai.Sentence, Where = "Settings › AI", ModuleCode = TenantConfig.AiGateway });

        var profileGaps = new List<string>();
        if (string.IsNullOrWhiteSpace(t.IdentificationNumber)) profileGaps.Add("company id");
        if (string.IsNullOrWhiteSpace(t.Street) || string.IsNullOrWhiteSpace(t.City)) profileGaps.Add("address");
        if (string.IsNullOrWhiteSpace(t.Email)) profileGaps.Add("e-mail");
        list.Add(profileGaps.Count == 0
            ? new Check { Level = Level.On, Title = "Company profile", Detail = "Id, address and e-mail filled in.", Where = "Settings › Company" }
            : new Check { Level = Level.Missing, Title = "Company profile", Detail = "Missing: " + string.Join(", ", profileGaps) + " (the documents print them).", Where = "Settings › Company › Edit" });

        var members = db.TenantMembershipSet.Where(m => m.Tenant == t && m.Active).ToList();
        var admins = members.Count(m => m.Role == TenantRole.OWNER || m.Role == TenantRole.ADMIN);
        list.Add(admins > 0
            ? new Check { Level = Level.On, Title = "People and roles", Detail = Texts.Format("{0} members, {1} administering.", members.Count, admins), Where = "Settings › Users and roles" }
            : new Check { Level = Level.Missing, Blocking = true, Title = "People and roles", Detail = "Nobody administers the company (owner or administrator).", Where = "Settings › Users and roles" });

        var dealSettings = db.DealSettingSet.Count(x => x.Tenant == t && !x.Archived);
        list.Add(dealSettings > 0
            ? new Check { Level = Level.On, Title = "Sales process", Detail = Texts.Format("{0} deal settings.", dealSettings), Where = "Settings › Sales process" }
            : new Check { Level = Level.Missing, Title = "Sales process", Detail = "No deal setting: a new deal starts without steps.", Where = "Settings › Sales process" });

        var templates = db.DocumentTemplateSet.Where(x => x.Tenant == t && !x.Archived).Select(x => x.Body).ToList();
        var withPrices = templates.Count(b => b != null && b.Contains(PriceSlots.Attribute));
        list.Add(withPrices > 0
            ? new Check { Level = Level.On, Title = "Offer template", Detail = Texts.Format("{0} templates, {1} with prices.", templates.Count, withPrices), Where = "Settings › Documents" }
            : new Check { Level = Level.Off, Title = "Offer template", Detail = "No template with a price block: offers show no prices.", Where = "Settings › Documents" });

        foreach (var spec in All.Where(x => x.Code != TenantConfig.AiGateway))
        {
            var st = StateOf(db, t, spec);
            if (st.Level == Level.Missing)
                list.Add(new Check { Level = Level.Missing, Title = spec.Title(), Detail = st.Sentence, Where = (spec.Group == "AI" ? "Settings › AI › " : "Settings › Modules › ") + spec.Title(), ModuleCode = spec.Code });
        }
        return list;
    }

    public static string ReadinessHtml(AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return "<p>" + E(App.Translations.Tenancy.HeadingNotMember) + ".</p>";
        TenantConfig.Warm(db, force: true);
        var checks = Readiness(db, t);
        var sb = new StringBuilder("<div class=\"rd\">");
        var gaps = checks.Count(c => c.Level == Level.Missing);
        sb.Append("<p class=\"rd-sum\">").Append(E(gaps == 0 ? "The company is ready." : Texts.Format("To fix: {0}.", gaps))).Append("</p>");
        foreach (var c in checks.OrderBy(c => c.Level == Level.Missing ? 0 : c.Level == Level.Off ? 1 : 2))
        {
            var cls = c.Level == Level.On ? "on" : c.Level == Level.Missing ? "miss" : "off";
            var label = c.Level == Level.On ? "OK" : c.Level == Level.Missing ? (c.Blocking ? "Missing – blocking" : "Missing") : "Recommended";
            sb.Append("<div class=\"rd-r ").Append(cls).Append("\"><span class=\"rd-s\">").Append(E(label)).Append("</span><span class=\"rd-b\"><b>")
              .Append(E(c.Title)).Append("</b> ").Append(E(c.Detail)).Append("</span><span class=\"rd-w\">");
            if (c.ModuleCode.Length > 0 && c.Level != Level.On)
                sb.Append("<a href=\"").Append(E(DetailUrl(c.ModuleCode))).Append("\">").Append(E(c.Where)).Append(" ›</a>");
            else
                sb.Append(E(c.Where));
            sb.Append("</span></div>");
        }
        return sb.Append("</div>").ToString();
    }

    public static string ReadinessCss() => ThemeCss.Apply(@"
.rd{display:flex;flex-direction:column;gap:6px}
.rd-sum{margin:0 0 6px;font-size:14px;font-weight:600;color:#131b1f}
.rd-r{display:grid;grid-template-columns:150px 1fr auto;gap:12px;align-items:baseline;border:1px solid #dfe5e3;border-radius:10px;padding:10px 14px;background:#ffffff;font-size:13px}
@media (max-width:700px){.rd-r{grid-template-columns:1fr}}
.rd-r.on{background:#dcf1e4;border-color:#9fd3b4}
.rd-r.miss{background:#fde8bf;border-color:#e9a23b}
.rd-s{font-size:12px;font-weight:600;color:#55626a}
.rd-r.on .rd-s{color:#1e6b4f}
.rd-r.miss .rd-s{color:#8a4b08}
.rd-b{color:#131b1f}
.rd-w{font-size:12px;color:#55626a;white-space:nowrap}
.rd-w a{color:#131b1f;font-weight:600}
");

    public static Dictionary<string, string> KnownOptions(string code, IDictionary<string, string> options, Action<string> warn)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var spec = TenantIntegrationAdmin.Specs.FirstOrDefault(x => x.Code == code);
        if (spec != null) foreach (var o in spec.Options) known.Add(o);
        if (code == TenantConfig.Research) foreach (var o in new[] { "searchTool", "maxRunsPerDay", "maxSearchesPerRun", "maxFetchesPerRun", "maxTurnsPerRun", "maxSecondsPerRun" }) known.Add(o);
        if (code == TenantConfig.Reports) { foreach (var r in ReportItems) known.Add(r.Option); known.Add(LegacySalesReport); }
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in options ?? new Dictionary<string, string>())
        {

            if (known.Contains(kv.Key) && !kv.Key.EndsWith("url", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("server", StringComparison.OrdinalIgnoreCase)) result[kv.Key] = kv.Value;
            else warn?.Invoke($"module {code}: option '{kv.Key}' is not one of its settings, skipped.");
        }
        return result;
    }
}
