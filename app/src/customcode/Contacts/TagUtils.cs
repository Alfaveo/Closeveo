namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

public static class TagPalette
{
    public sealed class Shade
    {
        public string Code = "";
        public string LightBack = "";
        public string LightText = "";
        public string DarkBack = "";
        public string DarkText = "";
        public Kanban.TagStyle Kanban;
    }

    public static readonly Shade[] All =
    {
        new Shade { Code = "GREY", LightBack = "#546e7a", LightText = "#ffffff", DarkBack = "#546e7a", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Secondary },
        new Shade { Code = "BLUE", LightBack = "#2563eb", LightText = "#ffffff", DarkBack = "#2563eb", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Primary },
        new Shade { Code = "GREEN", LightBack = "#15803d", LightText = "#ffffff", DarkBack = "#15803d", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Success },
        new Shade { Code = "YELLOW", LightBack = "#a16207", LightText = "#ffffff", DarkBack = "#a16207", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Warning },
        new Shade { Code = "ORANGE", LightBack = "#c2410c", LightText = "#ffffff", DarkBack = "#c2410c", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Warning },
        new Shade { Code = "RED", LightBack = "#dc2626", LightText = "#ffffff", DarkBack = "#dc2626", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Danger },
        new Shade { Code = "PURPLE", LightBack = "#7e22ce", LightText = "#ffffff", DarkBack = "#7e22ce", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Primary },
        new Shade { Code = "TEAL", LightBack = "#0f766e", LightText = "#ffffff", DarkBack = "#0f766e", DarkText = "#ffffff", Kanban = Kanban.TagStyle.Success },
    };

    public static Shade Of(string code) =>
        All.FirstOrDefault(s => string.Equals(s.Code, code, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static string NextCode(int existingTags) => All[Math.Abs(existingTags) % All.Length].Code;

    public static TagColour Next(AppDatabase db, IBusinessContext ctx) =>
        Entry(NextCode(Scope.Tags(db.TagSet, db, ctx).Count()));

    public static TagColour NextFor(AppDatabase db, Tenant tenant) =>
        Entry(NextCode(tenant == null ? db.TagSet.Count() : Scope.OfTenant(db, tenant, db.TagSet).Count()));

    public static TagColour Entry(string code) =>
        TagColour.AllEntries.FirstOrDefault(c => c.Code == code) ?? TagColour.GREY;

    public static string PillHtml(string name, string colourCode)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = Of(colourCode);
        return "<span class=\"rbc-event\" style=\"background-color:" + WebUtility.HtmlEncode(s.LightBack) + ";color:" + WebUtility.HtmlEncode(s.LightText)
            + ";font-size:12px;font-weight:500\">"
            + WebUtility.HtmlEncode(name.Trim()).Replace(" ", "&nbsp;") + "</span>";
    }

    public static string PillsHtml(IEnumerable<string> codeAndNames)
    {
        var parts = new List<string>();
        foreach (var item in codeAndNames ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrEmpty(item)) continue;
            var bar = item.IndexOf('|');
            var code = bar < 0 ? "" : item.Substring(0, bar);
            var name = bar < 0 ? item : item.Substring(bar + 1);
            var pill = PillHtml(name, code);
            if (pill.Length > 0) parts.Add(pill);
        }
        return string.Join(" ", parts);
    }

    public static string BoxHtml(IEnumerable<Tag> tags)
    {
        var list = (tags ?? Enumerable.Empty<Tag>()).Where(t => t != null && !string.IsNullOrWhiteSpace(t.Name))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (list.Count == 0) return "";
        var sb = new StringBuilder("<div class=\"tg-row\">");
        foreach (var t in list)
            sb.Append("<span class=\"tg-pill tg-").Append(Of(t.Colour?.Code).Code.ToLowerInvariant()).Append("\">")
              .Append(WebUtility.HtmlEncode(t.Name.Trim())).Append("</span>");
        return sb.Append("</div>").ToString();
    }

    public static string Css()
    {
        var sb = new StringBuilder();
        sb.Append(".tg-row{display:flex;flex-wrap:wrap;gap:6px;margin:0 0 8px 0}\n");
        sb.Append(".tg-pill{display:inline-block;border-radius:999px;padding:2px 10px;font-size:12px;font-weight:500;line-height:1.5;white-space:nowrap}\n");
        foreach (var s in All)
        {
            var c = ".tg-" + s.Code.ToLowerInvariant();
            sb.Append(c).Append("{background:").Append(s.LightBack).Append(";color:").Append(s.LightText)
              .Append(";background:light-dark(").Append(s.LightBack).Append(",").Append(s.DarkBack)
              .Append(");color:light-dark(").Append(s.LightText).Append(",").Append(s.DarkText).Append(")}\n");
        }
        return sb.ToString();
    }

    public static Kanban.Tag KanbanTag(Tag tag) => new Kanban.Tag(tag?.Name ?? "", Of(tag?.Colour?.Code).Kanban);
}

public static class TagRules
{

    public static bool IsDue(DateTime? lastDone, bool hasOpen, long? days, DateTime now)
    {
        if (days == null || days.Value < 1 || hasOpen) return false;
        return lastDone == null || lastDone.Value.Date <= now.Date.AddDays(-days.Value);
    }

    public static T ChooseAssignee<T>(bool forDeal, T templateDefault, T dealOwner, T territorySalesperson, T latestDealOwner) where T : class =>
        forDeal ? templateDefault ?? dealOwner : territorySalesperson ?? latestDealOwner ?? templateDefault;

    public static string Summary(string templateName, long? days) =>
        string.IsNullOrWhiteSpace(templateName) || days == null || days.Value < 1
            ? ""
            : Texts.Format(App.Translations.Tags.RuleSummary, templateName.Trim(), days.Value);

    public static bool IsOpen(ActivityState state) => state == ActivityState.NEW || state == ActivityState.AI;

    public static bool IsDone(ActivityState state) => state != null && !IsOpen(state) && state != ActivityState.CANCEL;

    public static string RunDue(AppDatabase db)
    {
        var created = 0;
        var now = DateTime.Now;
        TenantRun.Each(db, "TagRules", tenant => created += RunTenant(db, tenant, now), TimeSpan.FromMinutes(2));
        return created == 0 ? "" : created + " activities from tag rules";
    }

    public static int RunTenant(AppDatabase db, Tenant tenant, DateTime now)
    {
        var tagSet = tenant == null ? db.TagSet : Scope.OfTenant(db, tenant, db.TagSet);
        var tags = tagSet.Where(t => t.ActivityTemplate != null && t.RepeatEveryDays != null && t.RepeatEveryDays > 0).ToList();
        var created = 0;
        foreach (var tag in tags)
        {
            var template = tag.ActivityTemplate;
            if (template == null || template.Archived) continue;

            var templateId = template.Id;
            if (tenant != null && !Scope.OfTenant(db, tenant, db.DefaultActivitySet).Any(x => x.Id == templateId)) continue;
            try
            {
                created += tag.AppliesTo == TagAppliesTo.COMPANY ? RunCompanies(db, tenant, tag, template, now) : RunDeals(db, tenant, tag, template, now);
            }
            catch (Exception ex)
            {
                App.Log.Error($"TagRules: tag '{tag.Name}' failed: {ex.Message}", ex);
            }
        }
        return created;
    }

    private static int RunDeals(AppDatabase db, Tenant tenant, Tag tag, DefaultActivity template, DateTime now)
    {
        var tagId = tag.Id;
        var templateId = template.Id;
        var deals = (tenant == null ? db.DealSet : Scope.OfTenant(db, tenant, db.DealSet)).Where(d => d.Tags.Any(t => t.Id == tagId)
            && d.DealStage != DealStage._7WON && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED && d.DealStage != DealStage._0NONE).ToList();
        var created = 0;
        foreach (var deal in deals)
        {
            var dealId = deal.Id;
            var activities = db.ActivitySet.Where(a => a.DefaultActivity.Id == templateId && a.Deal.Id == dealId).ToList();
            if (!Due(activities, tag, now)) continue;
            var assignee = ChooseAssignee(true, template.DefaultAssignmentTo, deal.Owner, null, null);
            if (Create(db, tenant, tag, template, deal.Company, deal, assignee)) created++;
        }
        return created;
    }

    private static int RunCompanies(AppDatabase db, Tenant tenant, Tag tag, DefaultActivity template, DateTime now)
    {
        var tagId = tag.Id;
        var templateId = template.Id;
        var companies = (tenant == null ? db.CompanySet : Scope.OfTenant(db, tenant, db.CompanySet)).Where(c => c.Tags.Any(t => t.Id == tagId)).ToList();
        var created = 0;
        foreach (var company in companies)
        {
            var companyId = company.Id;

            var activities = db.ActivitySet.Where(a => a.DefaultActivity.Id == templateId
                && (a.Company.Id == companyId || a.Deal.Company.Id == companyId)).ToList();
            if (!Due(activities, tag, now)) continue;
            var salesperson = company.Territories.OrderBy(t => t.Name)
                .SelectMany(t => t.Salespeople.OrderBy(u => u.Name)).FirstOrDefault();
            var latestOwner = db.DealSet.Where(d => d.Company.Id == companyId && d.Owner != null && d.DealStage != DealStage._0NONE && d.DealStage != DealStage._8MERGED)
                .OrderByDescending(d => d.DateCreated).Select(d => d.Owner).FirstOrDefault();
            var assignee = ChooseAssignee(false, template.DefaultAssignmentTo, null, salesperson, latestOwner);
            if (Create(db, tenant, tag, template, company, null, assignee)) created++;
        }
        return created;
    }

    private static bool Due(List<Activity> activities, Tag tag, DateTime now)
    {
        var hasOpen = activities.Any(a => IsOpen(a.ActivityState));
        var lastDone = activities.Where(a => IsDone(a.ActivityState))
            .Select(a => (DateTime?)(a.PlannedTo ?? a.DateCreated)).Max();
        return IsDue(lastDone, hasOpen, tag.RepeatEveryDays, now);
    }

    private static bool Create(AppDatabase db, Tenant tenant, Tag tag, DefaultActivity template, Company company, Deal deal, AppUser assignee)
    {
        if (assignee == null)
        {
            App.Log.Warning($"TagRules: tag '{tag.Name}', {(deal != null ? "deal '" + deal.Name + "'" : "company '" + company?.Name + "'")}: nobody to assign the activity to, nothing created.");
            return false;
        }
        var marker = Texts.In(tenant, () => App.Translations.Tags.FromTag, tag.Name);
        var baseName = deal == null && company != null ? template.Name + ": " + company.Name : template.Name;
        var born = new Activity
        {
            Name = ActivityUtils.ComposeActivityName(baseName, deal, deal?.Contact),
            AssignedTo = assignee,
            PlannedTo = CallPlanner.PlanFor(assignee, DateTime.Now.AddDays(template.DaysOffset)),
            Duration = CallPlanner.TemplateDuration(template),
            Description = "<p><em>" + WebUtility.HtmlEncode(marker) + "</em></p>" + (template.Description ?? ""),
            Deal = deal,
            Company = company,
            Contact = deal?.Contact,
            Type = template.Type,
            DealStage = deal?.DealStage ?? DealStage._0NONE,
            DefaultActivity = template,
            Tenant = tenant ?? tag.Tenant,
        };

        AiOwnership.ApplyBirthState(db, born, template);
        var activity = db.ActivitySet.Add(born);
        if (deal != null)
            ProductFamilyUtils.SeedFromDeal(db, activity);
        db.SaveChanges();
        App.Log.Info($"TagRules: '{activity.Name}' created from tag '{tag.Name}' for {assignee.Name}");
        return true;
    }
}
