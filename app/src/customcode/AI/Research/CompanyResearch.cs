namespace Closeveo;

using System.Net;
using System.Text.Json;

public static class CompanyResearch
{
    public const string StatusQueued = "QUEUED";
    public const string StatusRunning = "RUNNING";
    public const string StatusDone = "DONE";
    public const string StatusFailed = "FAILED";

    public const string QueueName = "CompanyResearch";

    public static readonly TimeSpan RunningTooLong = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions StoredJson = new JsonSerializerOptions
    {
        IncludeFields = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static Func<DateTime> Now = () => DateTime.Now;

    public static CommandResult RequestForCompany(AppDatabase db, Company company) =>
        company == null ? new CommandResult(false, App.Translations.Research.Company) : Request(db, company);

    public static CommandResult RequestForAnalysis(AppDatabase db, ProcessAnalysis analysis) =>
        analysis == null ? new CommandResult(false, App.Translations.Research.Analysis) : Request(db, null, analysis);

    private static CommandResult Request(AppDatabase db, Company company, ProcessAnalysis analysis = null)
    {
        var settings = ResearchConfig.Current();
        if (!settings.Enabled)
            return new CommandResult(false, App.Translations.Research.CompanyResearchSwitchedOffFeature);

        var subject = SubjectOf(company, analysis);
        if (string.IsNullOrWhiteSpace(subject.Name) && string.IsNullOrWhiteSpace(subject.Web) && string.IsNullOrWhiteSpace(subject.Ico))
            return new CommandResult(false, App.Translations.Research.FillCompanyNameWebRegistration);

        var now = Now();
        var open = OpenReports(db, company, analysis);
        foreach (var stale in open.Where(r => now - r.DateCreated > RunningTooLong))
        {
            stale.Status = StatusFailed;
            stale.Error = App.Translations.Research.RunStoppedNoAnswer;
        }
        if (open.Any(r => now - r.DateCreated <= RunningTooLong))
            return new CommandResult(false, App.Translations.Research.ResearchCompanyAlreadyRunningResearch);

        var today = now.Date;

        var tenant = company?.Tenant ?? TenantMatch.TenantOf(db);
        var runsToday = tenant == null ? db.ResearchReportSet.Count(r => r.DateCreated >= today) : db.ResearchReportSet.Count(r => r.DateCreated >= today && r.Tenant == tenant);
        if (runsToday >= settings.MaxRunsPerDay)
            return new CommandResult(false, Texts.Format(App.Translations.Research.TodaySLimitCompanyResearch, settings.MaxRunsPerDay));
        if (tenant != null)
        {
            var tenantLimit = db.TenantSubscriptionSet.Where(s => s.Tenant == tenant).Select(s => s.ResearchRunsPerDay).FirstOrDefault();
            if (tenantLimit > 0 && db.ResearchReportSet.Count(r => r.DateCreated >= today && r.Tenant == tenant) >= tenantLimit)
                return new CommandResult(false, Texts.Format(App.Translations.Research.TodaySLimitCompanyResearch2, tenantLimit, tenant.Code));
        }

        var report = db.ResearchReportSet.Add(new ResearchReport
        {

            Tenant = tenant,
            Company = company,
            Analysis = analysis,
            Subject = Shorten(subject.Name ?? subject.Web ?? subject.Ico, 200),
            Url = subject.Web ?? "",
            Status = StatusQueued,
        });
        db.SaveChangesWithoutEventPropagation();
        EngineQueue.Enqueue(db, EngineQueue.KindResearch, QueueName, payload: report.Id.ToString(), detail: report.Subject);
        return new CommandResult(true, App.Translations.Research.ResearchStartedResearchTabShows);
    }

    public static string RunForAnalysis(AppDatabase db, ProcessAnalysis analysis)
    {
        var settings = ResearchConfig.Current();
        if (!settings.Enabled)
            return "skipped: company research is switched off (Settings › Modules › Company research)";
        var subject = SubjectOf(null, analysis);
        if (string.IsNullOrWhiteSpace(subject.Name) && string.IsNullOrWhiteSpace(subject.Web) && string.IsNullOrWhiteSpace(subject.Ico))
            return "skipped: no company name, web or registration number";
        var today = Now().Date;
        var analysisTenant = analysis.Product?.Tenant ?? TenantMatch.TenantOf(db);
        var runs = db.ResearchReportSet.Count(r => r.DateCreated >= today && r.Tenant == analysisTenant);
        if (runs >= settings.MaxRunsPerDay)
            return $"skipped: today's limit of {settings.MaxRunsPerDay} research runs is used up (Settings › Modules › Company research)";

        var report = db.ResearchReportSet.Add(new ResearchReport
        {
            Tenant = analysisTenant,
            Analysis = analysis,
            Subject = Shorten(subject.Name ?? subject.Web ?? subject.Ico, 200),
            Url = subject.Web ?? "",
            Status = StatusQueued,
        });
        db.SaveChangesWithoutEventPropagation();
        return Run(db, report);
    }

    private static List<ResearchReport> OpenReports(AppDatabase db, Company company, ProcessAnalysis analysis)
    {
        if (company != null)
            return db.ResearchReportSet.Where(r => r.Company == company && (r.Status == StatusQueued || r.Status == StatusRunning)).ToList();
        return db.ResearchReportSet.Where(r => r.Analysis == analysis && (r.Status == StatusQueued || r.Status == StatusRunning)).ToList();
    }

    internal sealed class Subject
    {
        public string Name;
        public string Web;
        public string Ico;
        public string Vat;
        public string Country;
        public List<string> PersonNames = new List<string>();
    }

    internal static Subject SubjectOf(Company company, ProcessAnalysis analysis = null)
    {
        var s = new Subject();
        if (analysis != null && company == null)
        {

            s.Name = analysis.Autopilot ? Blank(ConfigurationVersions.RootOf(analysis.Product)?.Name) ?? Blank(analysis.Name) : Blank(analysis.Name);
            s.Web = (analysis.SourceUrls ?? "").Split(new[] { '\n', ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim()).FirstOrDefault(u => u.Contains('.'));
            s.Ico = Blank(analysis.RegistrationNumber);
            if (s.Ico != null || s.Web != null)
                s.Country = CompanyRegistry.CountryOf(null, null, s.Ico, null, s.Web, null, null);
            return s;
        }
        if (company != null)
        {
            s.Name = Blank(company.Name);
            s.Web = Blank(company.Web);
            s.Ico = Blank(company.ICO);
            s.Vat = Blank(company.VAT);
            s.Country = CompanyRegistry.CountryOf(company, null, null);
            foreach (var c in company.Contacts ?? Enumerable.Empty<Contact>())
                if (!string.IsNullOrWhiteSpace(c?.Name)) s.PersonNames.Add(c.Name);
        }
        return s;
    }

    internal static string BuildInput(Subject s)
    {
        var sb = new StringBuilder("Company to research:\n");
        if (s.Name != null) sb.Append("Name: ").Append(s.Name).Append('\n');
        if (s.Web != null) sb.Append("Web: ").Append(s.Web).Append('\n');
        if (s.Ico != null) sb.Append("Registration number: ").Append(s.Ico).Append('\n');
        if (s.Vat != null) sb.Append("VAT: ").Append(s.Vat).Append('\n');
        if (s.Country != null) sb.Append("Country: ").Append(s.Country).Append('\n');
        return sb.ToString();
    }

    public static string RunQueued(AppDatabase db, EngineRun row)
    {
        if (!Guid.TryParse(row?.Payload, out var id))
            throw new BusinessException(App.Translations.Research.ResearchRowCarriesReportId);
        var report = db.ResearchReportSet.FirstOrDefault(r => r.Id == id)
            ?? throw new BusinessException(Texts.Format(App.Translations.Research.ResearchReportLongerExists, id));
        return Run(db, report);
    }

    public static string Run(AppDatabase db, ResearchReport report)
    {
        var settings = ResearchConfig.Current();
        report.Status = StatusRunning;
        report.Error = "";
        db.SaveChangesWithoutEventPropagation();

        try
        {
            if (!settings.Enabled)
                throw new BusinessException(App.Translations.Research.CompanyResearchSwitchedOffFeature);
            var subject = SubjectOf(report.Company, report.Analysis);
            var prompt = PromptLookup.Require(db, DefaultPromptFor.RESEARCH, null, "company research");
            var spec = AiService.ResolveSpec(prompt);
            var context = new ToolContext { Db = db, PersonNames = subject.PersonNames };
            if (subject.Country != null) context.Facts["country"] = subject.Country;

            ToolLoopResult result;
            using (AiCostLedger.Label(prompt.Name))
                result = ToolLoop.Run(db, spec, prompt.Prompt + "\n\n" + FactSheet.Contract, BuildInput(subject),
                    ResearchTools.All(settings), settings.Budget(), context);

            var sheet = FactSheet.Parse(result.Text, result.Sources);
            var filled = report.Company != null ? ApplyToCompany(report.Company, sheet) : new List<string>();

            report.Status = StatusDone;
            report.FactsJson = JsonSerializer.Serialize(new { facts = sheet.Facts, summary = sheet.Summary, summarySources = sheet.SummarySources, dropped = sheet.Dropped }, StoredJson);
            report.SourcesJson = JsonSerializer.Serialize(result.Sources, StoredJson);
            report.TraceJson = JsonSerializer.Serialize(result.Trace, StoredJson);
            report.Model = result.Model ?? "";
            report.Cost = result.Cost ?? 0;
            report.Turns = result.Turns;
            report.ToolCalls = result.ToolCalls;
            report.Filled = string.Join(", ", filled);
            report.FactSheetHtml = sheet.ToHtml(null);
            db.SaveChangesWithoutEventPropagation();

            var text = $"{sheet.Facts.Count} fact(s), filled {filled.Count} field(s){(filled.Count > 0 ? ": " + report.Filled : "")}; "
                + $"{result.Turns} turn(s), {result.ToolCalls} tool call(s)" + (result.StoppedBy != null ? $", stopped by {result.StoppedBy}" : "");
            App.Log.Info($"CompanyResearch '{report.Subject}': {text}.");
            return text;
        }
        catch (Exception ex)
        {
            report.Status = StatusFailed;
            report.Error = Shorten($"{ex.GetType().Name}: {ex.Message}", 2000);
            try { db.SaveChangesWithoutEventPropagation(); }
            catch (Exception saveEx) { App.Log.Warning($"CompanyResearch: could not save the failed report: {saveEx.Message}"); }
            throw;
        }
    }

    internal static List<string> ApplyToCompany(Company company, FactSheet sheet)
    {
        var filled = new List<string>();
        void Set(string label, Func<string> current, Action<string> write, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || !string.IsNullOrWhiteSpace(current())) return;
            write(value);
            filled.Add(label);
        }
        Set("Web", () => company.Web, v => company.Web = v, sheet.Value("web"));
        Set("Industry", () => company.Industry, v => company.Industry = v, sheet.Value("industry"));
        Set("LinkedIn", () => company.LinkedIn, v => company.LinkedIn = v, sheet.Value("linkedin"));
        Set("Country", () => company.Country, v => company.Country = v, sheet.Value("country"));
        Set("Profile", () => StripHtml(company.Profile), v => company.Profile = v, ProfileOf(sheet));
        Set("ICO", () => company.ICO, v => company.ICO = v, sheet.Value("registration_number"));
        if (company.Placeholder && InquiryIdentityUtils.Digits(company.ICO).Length > 0)
            company.Placeholder = false;
        Set("VAT", () => company.VAT, v => company.VAT = v, sheet.Value("vat"));

        if (string.IsNullOrWhiteSpace(company.Street) && string.IsNullOrWhiteSpace(company.City) && string.IsNullOrWhiteSpace(company.ZIP)
            && sheet.Value("street") != null && sheet.Value("city") != null)
        {
            company.Street = sheet.Value("street");
            company.City = sheet.Value("city");
            company.ZIP = sheet.Value("zip") ?? "";
            filled.Add("Address");
        }
        if (company.Size <= 0 && int.TryParse(sheet.Value("employees"), out var employees) && employees > 0)
        {
            company.Size = employees;
            filled.Add("Size");
        }
        return filled;
    }

    private static string ProfileOf(FactSheet sheet)
    {
        if (string.IsNullOrWhiteSpace(sheet.Summary)) return null;
        var products = sheet.Value("products");
        return "<p>" + FactSheet.Enc(sheet.Summary) + "</p>"
            + (products == null ? "" : "<p>" + FactSheet.Enc(products) + "</p>");
    }

    public static string HtmlForCompany(AppDatabase db, Company company) =>
        company == null ? "" : Html(db.ResearchReportSet.Where(r => r.Company == company).OrderByDescending(r => r.DateCreated).Take(5).ToList());

    public static string HtmlForAnalysis(AppDatabase db, ProcessAnalysis analysis) =>
        analysis == null ? "" : Html(db.ResearchReportSet.Where(r => r.Analysis == analysis).OrderByDescending(r => r.DateCreated).Take(5).ToList());

    internal static string Html(List<ResearchReport> reports)
    {
        if (reports.Count == 0)
            return "<p>" + FactSheet.Enc(App.Translations.Research.TabNoResearch) + "</p>";
        var latest = reports[0];
        var when = latest.DateCreated.ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        switch (latest.Status)
        {
            case StatusQueued:
            case StatusRunning:
                sb.Append(Now() - latest.DateCreated > RunningTooLong
                    ? "<p>" + FactSheet.Enc(Texts.Format(App.Translations.Research.TabStalled, when)) + "</p>"
                    : "<p>" + FactSheet.Enc(Texts.Format(App.Translations.Research.TabRunning, when)) + "</p>");
                break;
            case StatusFailed:
                sb.Append("<p>" + FactSheet.Enc(Texts.Format(App.Translations.Research.TabFailed, when, latest.Error)) + "</p>");
                break;
            default:
                sb.Append("<p style=\"color:#666\">" + FactSheet.Enc(Texts.Format(App.Translations.Research.TabDone, when, latest.Model, latest.Turns, latest.ToolCalls))
                    + $"{(latest.Cost > 0 ? $", {latest.Cost.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)} USD" : "")}"
                    + FactSheet.Enc(string.IsNullOrWhiteSpace(latest.Filled) ? App.Translations.Research.TabNothingWritten : Texts.Format(App.Translations.Research.TabFilled, latest.Filled))
                    + "</p>");
                sb.Append(latest.FactSheetHtml ?? "");
                break;
        }
        if (reports.Count > 1)
            sb.Append("<p style=\"color:#888;font-size:12px\">" + FactSheet.Enc(Texts.Format(App.Translations.Research.TabEarlierRuns, reports.Count - 1)) + "</p>");
        return sb.ToString();
    }

    private static string Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string StripHtml(string s) =>
        string.IsNullOrWhiteSpace(s) ? s : System.Text.RegularExpressions.Regex.Replace(s, "<[^>]+>", "").Trim();

    private static string Shorten(string s, int max) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + "…";
}
