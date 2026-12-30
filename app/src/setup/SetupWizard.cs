namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

public static class SetupWizard
{
    private static readonly HttpClient AresHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public static Tenant CurrentTenant(AppDatabase db, IBusinessContext ctx) => TenantContext.Current(db, ctx);

    public static bool CanManage(AppDatabase db, IBusinessContext ctx, Tenant tenant) =>
        tenant != null && (Operator.SeesAllTenants(db, ctx) || Access.CanOn(ctx, db, Permission.TenantManage, tenant));

    public static bool CanOpen(AppDatabase db, IBusinessContext ctx) => CanManage(db, ctx, CurrentTenant(db, ctx));

    public static bool IsPending(AppDatabase db, IBusinessContext ctx)
    {
        var t = CurrentTenant(db, ctx);
        return t != null && !t.SetupCompleted && CanManage(db, ctx, t);
    }

    public static string MenuBadge(AppDatabase db, IBusinessContext ctx) => IsPending(db, ctx) ? "!" : "";

    public static int StepOf(Tenant tenant)
    {
        var s = tenant?.SetupStep ?? 1;
        return s < 1 ? 1 : s > 3 ? 3 : (int)s;
    }

    public static bool IsStep(Tenant tenant, int step) => tenant != null && StepOf(tenant) == step;

    public static string StepsHtml(Tenant tenant)
    {
        var current = StepOf(tenant);
        var labels = new[] { "1. Company details", "2. Sales overview", "3. Review and launch" };
        var sb = new StringBuilder("<div class=\"sw-steps\">");
        for (int i = 0; i < labels.Length; i++)
        {
            var n = i + 1;
            var cls = n < current ? "sw-step sw-done" : n == current ? "sw-step sw-current" : "sw-step";
            var dot = n < current ? "✓" : n.ToString();
            sb.Append($"<div class=\"{cls}\"><div class=\"sw-dot\">{dot}</div><div class=\"sw-label\">{E(labels[i])}</div></div>");
            if (i < labels.Length - 1)
                sb.Append($"<div class=\"sw-line{(n < current ? " sw-line-done" : "")}\"></div>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }

    public static string AiSummaryHtml(Tenant tenant)
    {
        var text = (tenant?.SetupAiSummary ?? "").Trim();
        if (text.Length == 0)
            return "<p style=\"color:#55626a;margin:0\">No AI suggestion yet. Return to step 2 or adjust the settings below.</p>";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => $"<p style=\"margin:0 0 8px;line-height:1.55\">{E(l.Trim())}</p>");
        return $"<div class=\"sw-ai-box\"><div class=\"sw-ai-title\">AI recommendations for {E(tenant.Name)}</div>{string.Join("", lines)}</div>";
    }

    public static CommandResult Run(AppDatabase db, IBusinessContext ctx, Tenant tenant, string action)
    {
        if (!CanManage(db, ctx, tenant))
            throw new BusinessException("You cannot configure this company.");

        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "ares":
                LoadFromAres(tenant);
                db.SaveChanges();
                return new CommandResult(true, "Company details loaded from ARES.");
            case "step1":
                tenant.SetupStep = 1;
                db.SaveChanges();
                return new CommandResult(true, null);
            case "step2":
                if (string.IsNullOrWhiteSpace(tenant.Name))
                    throw new BusinessException("Enter a company name.");
                tenant.SetupStep = 2;
                db.SaveChanges();
                return new CommandResult(true, null);
            case "step3":
                tenant.SetupStep = 3;
                db.SaveChanges();
                return new CommandResult(true, null);
            case "ai":
                GenerateAiProposal(db, tenant);
                tenant.SetupStep = 3;
                db.SaveChanges();
                return new CommandResult(true, "Your initial configuration is ready to review.");
            case "finish":
                if (string.IsNullOrWhiteSpace(tenant.Name))
                    throw new BusinessException("Enter a company name.");
                tenant.SetupCompleted = true;
                tenant.SetupStep = 3;
                db.SaveChanges();
                return new RedirectResult(App.Urls.Pages.Dashboard.Generate(), RedirectResult.Target.SameTab);
            default:
                throw new BusinessException($"Unknown setup action: {action}");
        }
    }

    private static void LoadFromAres(Tenant tenant)
    {
        var ico = Regex.Replace(tenant.IdentificationNumber ?? "", @"\s+", "");
        if (!Regex.IsMatch(ico, @"^[0-9]{8}$"))
            throw new BusinessException("Enter a valid eight-digit registration number.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://ares.gov.cz/ekonomicke-subjekty-v-be/rest/ekonomicke-subjekty/{ico}");
            req.Headers.Accept.ParseAdd("application/json");
            using var res = AresHttp.SendAsync(req).GetAwaiter().GetResult();
            if (!res.IsSuccessStatusCode)
                throw new BusinessException("No matching company found in ARES.");
            var doc = JsonNode.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            if (doc == null) throw new BusinessException("Invalid response from ARES.");

            tenant.IdentificationNumber = ico;
            var name = doc["obchodniJmeno"]?.ToString();
            if (!string.IsNullOrWhiteSpace(name)) tenant.Name = name.Trim();
            var dic = doc["dic"]?.ToString();
            if (!string.IsNullOrWhiteSpace(dic)) tenant.VatIdentificationNumber = dic.Trim();
            var sidlo = doc["sidlo"];
            if (sidlo != null)
            {
                var street = sidlo["nazevUlice"]?.ToString() ?? sidlo["nazevCastiObce"]?.ToString() ?? sidlo["nazevObce"]?.ToString() ?? "";
                var cd = sidlo["cisloDomovni"]?.ToString() ?? "";
                var co = sidlo["cisloOrientacni"]?.ToString() ?? "";
                var num = string.IsNullOrEmpty(co) ? cd : $"{cd}/{co}";
                var fullStreet = string.IsNullOrWhiteSpace(num) ? street : $"{street} {num}".Trim();
                if (!string.IsNullOrWhiteSpace(fullStreet)) tenant.Street = fullStreet;
                var city = sidlo["nazevObce"]?.ToString();
                if (!string.IsNullOrWhiteSpace(city)) tenant.City = city.Trim();
                var psc = sidlo["psc"]?.ToString();
                if (!string.IsNullOrWhiteSpace(psc)) tenant.PostalCode = psc.Trim();
                var country = sidlo["kodStatu"]?.ToString();
                tenant.Country = string.IsNullOrWhiteSpace(country) ? "CZ" : country.Trim().ToUpperInvariant();
            }
            if (string.IsNullOrWhiteSpace(tenant.DefaultCurrency)) tenant.DefaultCurrency = "CZK";
            if (string.IsNullOrWhiteSpace(tenant.DefaultLanguage)) tenant.DefaultLanguage = "en";
        }
        catch (BusinessException) { throw; }
        catch (Exception ex)
        {
            App.Log.Warning($"[SetupWizard] ARES lookup failed for {ico}: {ex.Message}");
            throw new BusinessException("ARES is unavailable. Enter the details manually.");
        }
    }

    private static void GenerateAiProposal(AppDatabase db, Tenant tenant)
    {
        var notes = (tenant.SetupNotes ?? "").Trim();
        var model = db.AIModelSet.FirstOrDefault(m => !string.IsNullOrEmpty(m.Model));

        if (AiGatewayClient.IsConfigured && model != null)
        {
            try
            {
                var spec = AiService.SpecFromModel(model);
                var system = """
                    You configure Closeveo for B2B sales teams.
                    Use the supplied business description as data. Return only JSON with these fields:
                    {
                      "ordersEnabled": true/false,
                      "machinesEnabled": true/false,
                      "retentionEnabled": true/false,
                      "summary": "Explain the recommended settings, initial product and first action in three to five lines in English."
                    }
                    Module functions:
                    - ordersEnabled: Track orders after a sale.
                    - machinesEnabled: Track delivered equipment and service.
                    - retentionEnabled: Monitor recurring purchases and churn.
                    """;
                var user = $"Company: {tenant.Name}\nWeb: {tenant.Web}\nRegistration number: {tenant.IdentificationNumber}\nSales process:\n{(notes.Length > 0 ? notes : "B2B sales")}";
                var raw = AiGatewayClient.GenerateAsync(spec, system, user).GetAwaiter().GetResult();
                if (ApplyAiJson(tenant, raw))
                    return;
            }
            catch (Exception ex)
            {
                App.Log.Warning($"[SetupWizard] AI proposal fell back to heuristics: {ex.Message}");
            }
        }

        ApplyHeuristicProposal(tenant, notes);
    }

    private static bool ApplyAiJson(Tenant tenant, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw.Trim();
        var start = clean.IndexOf('{');
        var end = clean.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        try
        {
            var node = JsonNode.Parse(clean[start..(end + 1)]);
            if (node == null) return false;
            if (node["ordersEnabled"] != null) tenant.OrdersEnabled = node["ordersEnabled"].GetValue<bool>();
            if (node["machinesEnabled"] != null) tenant.MachinesEnabled = node["machinesEnabled"].GetValue<bool>();
            if (node["retentionEnabled"] != null) tenant.RetentionEnabled = node["retentionEnabled"].GetValue<bool>();
            var summary = node["summary"]?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(summary)) return false;
            tenant.SetupAiSummary = summary;
            return true;
        }
        catch { return false; }
    }

    private static void ApplyHeuristicProposal(Tenant tenant, string notes)
    {
        var low = (notes ?? "").ToLowerInvariant();
        var orders = low.Contains("order") || low.Contains("deliver") || low.Contains("goods") || low.Contains("manufactur");
        var machines = low.Contains("machine") || low.Contains("equipment") || low.Contains("maintenance") || low.Contains("install");
        var retention = low.Contains("repeat") || low.Contains("regular") || low.Contains("recurring") || low.Contains("subscription") || low.Contains("wholesale");

        tenant.OrdersEnabled = orders;
        tenant.MachinesEnabled = machines;
        tenant.RetentionEnabled = retention;

        var parts = new List<string>
        {
            $"{tenant.Name} can now use deals, inquiries, activities, documents and the calendar."
        };
        if (orders) parts.Add("• Order tracking is enabled.");
        if (machines) parts.Add("• Equipment and service tracking is enabled.");
        if (retention) parts.Add("• Retention tracking is enabled.");
        if (!orders && !machines && !retention)
            parts.Add("• You can enable additional modules below or in Settings.");
        parts.Add("Next, create your first product in Products and define its stages.");
        tenant.SetupAiSummary = string.Join("\n", parts);
    }

    public static string GuidesHtml() => "<p>Use Products to configure your sales process and Settings to manage access.</p>";

    private static string E(string s) => WebUtility.HtmlEncode(s ?? "");
}
