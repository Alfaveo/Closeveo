namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

public static class CompanyCountry
{
    public const string TaskName = "Fill in the country";

    public static readonly string[] StagesNeedingCountry = { "5FOLLOWUP", "6CONTRACT", "7WON" };

    public static bool Has(Company company) => ErpMapper.NormalizeCountry(company?.Country) != null;

    public static bool NeedsCountryAt(DealStage stage) =>
        stage != null && StagesNeedingCountry.Contains(stage.Code);

    public sealed class FillResult
    {
        public int Examined;
        public int Filled;
        public List<string> FilledLabels = new List<string>();
        public List<string> Remaining = new List<string>();

        public string Describe()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"{Examined} companies without a country examined, {Filled} filled in from their own data");
            if (FilledLabels.Count > 0)
                sb.Append(": ").Append(string.Join(", ", FilledLabels.Take(50))).Append(FilledLabels.Count > 50 ? ", ..." : "");
            sb.Append(". ");
            sb.Append(Remaining.Count == 0
                ? "Every company has a country now."
                : $"{Remaining.Count} still without a country (fill them in by hand): " + string.Join(", ", Remaining.Take(200)) + (Remaining.Count > 200 ? ", ..." : ""));
            return sb.ToString();
        }
    }

    public static FillResult FillAll(AppDatabase db, bool save = true)
    {
        var result = new FillResult();
        var companies = db.CompanySet.ToList().Where(c => !Has(c)).ToList();
        result.Examined = companies.Count;

        var lostOnly = new HashSet<Guid>();
        try
        {
            var deals = db.DealSet.ToList();
            foreach (var g in deals.Where(d => d.Company != null).GroupBy(d => d.Company.Id))
                if (g.All(d => d.DealStage == DealStage._9LOST || d.DealStage == DealStage._8MERGED || d.DealStage == DealStage._0NONE))
                    lostOnly.Add(g.Key);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CompanyCountry.FillAll: deals could not be read for the LOST filter: {ex.Message}");
        }

        foreach (var c in companies)
        {
            var derived = ErpMapper.DerivedCountry(c);
            if (derived != null)
            {
                c.Country = derived;
                result.Filled++;
                result.FilledLabels.Add($"{c.Name} = {derived}");
            }
            else
                result.Remaining.Add(c.Name + (lostOnly.Contains(c.Id) ? " (lost deals only)" : ""));
        }
        result.Remaining = result.Remaining.OrderBy(x => x.EndsWith("(lost deals only)")).ThenBy(x => x).ToList();

        if (save && result.Filled > 0)
            db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"CompanyCountry.FillAll: {result.Describe()}");
        return result;
    }

    public static bool FillFromData(Company company)
    {
        if (company == null || Has(company))
            return false;
        var derived = ErpMapper.DerivedCountry(company);
        if (derived == null)
            return false;
        company.Country = derived;
        return true;
    }

    public static string OnCompanySaved(AppDatabase db, Company company, IBusinessContext ctx)
    {
        if (db == null || company == null)
            return "no company";
        if (FillFromData(company))
        {
            db.SaveChangesWithoutEventPropagation();
            CloseTasks(db, company);
            return $"country filled in as {company.Country} from the company's data";
        }
        if (Has(company))
        {
            CloseTasks(db, company);
            return "country known";
        }

        var deals = db.DealSet.Where(d => d.Company == company && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED && d.DealStage != DealStage._0NONE).ToList()
            .OrderByDescending(d => d.DealStage?.Probability ?? 0m)
            .ThenByDescending(d => d.DateCreated)
            .ToList();
        if (deals.Count == 0)
            return "no live deal - no task";

        var deal = deals.First();
        var owner = deal.Owner ?? UserOf(db, ctx);
        var task = EnsureTask(db, company, deal, owner);
        return task == null ? "task exists" : $"task '{TaskName}' created for {owner?.Name ?? "-"}";
    }

    public static string OnDealStageChanged(AppDatabase db, Deal deal)
    {
        if (db == null || deal?.Company == null)
            return "no company";
        var company = deal.Company;
        if (deal.DealStage == DealStage._9LOST || deal.DealStage == DealStage._8MERGED)
        {
            var others = db.DealSet.Where(d => d.Company == company && d != deal).ToList()
                .Any(d => d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED && NeedsCountryAt(d.DealStage));
            if (!others)
                CloseTasks(db, company);
            return deal.DealStage == DealStage._8MERGED ? "merged - ignored" : "lost - ignored";
        }
        if (!NeedsCountryAt(deal.DealStage))
            return "stage does not need the country yet";
        if (FillFromData(company))
        {
            db.SaveChangesWithoutEventPropagation();
            CloseTasks(db, company);
            return $"country filled in as {company.Country} from the company's data";
        }
        if (Has(company))
            return "country known";
        var task = EnsureTask(db, company, deal, deal.Owner);
        return task == null ? "task exists" : $"task '{TaskName}' created for {deal.Owner?.Name ?? "-"}";
    }

    public static Activity EnsureTask(AppDatabase db, Company company, Deal deal, AppUser owner)
    {
        if (OpenTasks(db, company).Any())
            return null;
        if (owner == null)
        {
            App.Log.Warning($"CompanyCountry: no owner for the task on company '{company.Name}' - nothing created");
            return null;
        }
        try
        {

            var tenant = company.Tenant ?? deal?.Tenant;
            var text = Texts.In(tenant, () => App.Translations.Contacts.FillCountryText, company.Name);
            var task = db.ActivitySet.Add(new Activity
            {
                Name = $"{LocalTaskName(tenant)}: {company.Name}",
                Description = WebUtility.HtmlEncode(text),
                Type = ActivityType.Note,
                ActivityState = ActivityState.NEW,
                Tenant = tenant,
                Deal = deal,
                Contact = deal?.Contact,
                AssignedTo = owner,
                PlannedTo = DateTime.Now,
            });
            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"CompanyCountry: task '{task.Name}' created for {owner.Name}");
            return task;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CompanyCountry: the task for '{company.Name}' could not be created: {ex.Message}");
            return null;
        }
    }

    public static List<Activity> OpenTasks(AppDatabase db, Company company)
    {
        if (db == null || company == null)
            return new List<Activity>();
        var local = LocalTaskName(company.Tenant);
        var prefix = TaskName + ": " + company.Name;
        var localPrefix = local + ": " + company.Name;
        return db.ActivitySet
            .Where(a => a.ActivityState == ActivityState.NEW && a.Type == ActivityType.Note && (a.Name.StartsWith(TaskName) || a.Name.StartsWith(local)))
            .ToList()
            .Where(a => string.Equals(a.Name, prefix, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(a.Name, localPrefix, StringComparison.OrdinalIgnoreCase)
                     || (a.Deal != null && a.Deal.Company != null && a.Deal.Company.Id == company.Id))
            .ToList();
    }

    private static string LocalTaskName(Tenant tenant) => Texts.In(tenant, () => App.Translations.Contacts.FillCountryTask);

    public static int CloseTasks(AppDatabase db, Company company)
    {
        var n = 0;
        foreach (var task in OpenTasks(db, company))
        {
            try
            {
                if (task.CanChangeState(ActivityState.CLOSE))
                {
                    task.ActivityState = ActivityState.CLOSE;
                    n++;
                }
            }
            catch (Exception ex)
            {
                App.Log.Warning($"CompanyCountry: task '{task.Name}' could not be closed: {ex.Message}");
            }
        }
        if (n > 0)
            db.SaveChangesWithoutEventPropagation();
        return n;
    }

    private static AppUser UserOf(AppDatabase db, IBusinessContext ctx)
    {
        try
        {
            return ctx?.User == null ? null : db.AppUserSet.FirstOrDefault(u => u.Account == ctx.User);
        }
        catch
        {
            return null;
        }
    }
}
