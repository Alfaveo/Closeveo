namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public interface ITenantOwned
{
    Tenant Tenant { get; set; }
}

public partial class Company : ITenantOwned { }
public partial class Deal : ITenantOwned { }
public partial class Activity : ITenantOwned { }
public partial class ErpLink : ITenantOwned { }
public partial class ErpTarget : ITenantOwned { }
public partial class Product : ITenantOwned { }
public partial class DefaultActivity : ITenantOwned { }
public partial class InquirySource : ITenantOwned { }
public partial class DealSetting : ITenantOwned { }
public partial class PromptSetting : ITenantOwned { }
public partial class DocumentTemplate : ITenantOwned { }
public partial class Tag : ITenantOwned { }
public partial class SalesTarget : ITenantOwned { }
public partial class Mailbox : ITenantOwned { }
public partial class ProductChat : ITenantOwned { }
public partial class Contact : ITenantOwned { }
public partial class GeneratedDocument : ITenantOwned { }
public partial class Attachment : ITenantOwned { }
public partial class ResearchReport : ITenantOwned { }
public partial class TextChat : ITenantOwned { }
public partial class AiUsage : ITenantOwned { }
public partial class AILog : ITenantOwned { }
public partial class EngineRun : ITenantOwned { }
public partial class MailQueue : ITenantOwned { }
public partial class WebhookHistory : ITenantOwned { }
public partial class NumberSeries : ITenantOwned { }
public partial class TenantSubscription : ITenantOwned { }
public partial class TenantUsage : ITenantOwned { }
public partial class TenantInvite : ITenantOwned { }
public partial class Establishment : ITenantOwned { }
public partial class Territory : ITenantOwned { }
public partial class Machine : ITenantOwned { }
public partial class AiDaySummary : ITenantOwned { }
public partial class OrderReading : ITenantOwned { }
public partial class MeetingType : ITenantOwned { }
public partial class Booking : ITenantOwned { }
public partial class Role : ITenantOwned { }
public partial class SalesOrder : ITenantOwned { }
public partial class InquiryImportJob : ITenantOwned { }
public partial class StageCriterion : ITenantOwned { }
public partial class DealCriterion : ITenantOwned { }

public static class Scope
{

    public static bool CanSeeAllDeals(AppDatabase db, IBusinessContext ctx) => IsTechnical(ctx) || Access.ManagesCurrentTenant(db, ctx);
    public static bool CanSeeAllActivities(AppDatabase db, IBusinessContext ctx) => IsTechnical(ctx) || Access.ManagesCurrentTenant(db, ctx);

    public static bool CanSeeSystemSteps(AppDatabase db, IBusinessContext ctx) => IsTechnical(ctx) || VisibilityScope.PreferencesOf(db, ctx).ShowSystem;
    private static bool IsTechnical(IBusinessContext ctx) => TenantContext.IsTechnical(ctx);

    public static IQueryable<T> Of<T>(AppDatabase db, IBusinessContext ctx, IQueryable<T> set) where T : class, ITenantOwned
    {
        object s = set;
        switch (s)
        {
            case IQueryable<Company> x: return (IQueryable<T>)Companies(x, db, ctx);
            case IQueryable<Deal> x: return (IQueryable<T>)Deals(x, db, ctx);
            case IQueryable<Activity> x: return (IQueryable<T>)Activities(x, db, ctx);
            case IQueryable<ErpLink> x: return (IQueryable<T>)ErpLinks(x, db, ctx);
            case IQueryable<ErpTarget> x: return (IQueryable<T>)ErpTargets(x, db, ctx);
            case IQueryable<Product> x: return (IQueryable<T>)Products(x, db, ctx);
            case IQueryable<Contact> x: return (IQueryable<T>)Contacts(x, db, ctx);
            case IQueryable<GeneratedDocument> x: return (IQueryable<T>)Documents(x, db, ctx);
            case IQueryable<Attachment> x: return (IQueryable<T>)Attachments(x, db, ctx);
            case IQueryable<Mailbox> x: return (IQueryable<T>)Mailboxes(x, db, ctx);
            default: return Owned(set, db, ctx);
        }
    }

    private sealed class Captured
    {
        public Tenant Tenant;
    }

    public static IQueryable<T> Owned<T>(IQueryable<T> set, AppDatabase db, IBusinessContext ctx) where T : class, ITenantOwned
    {
        return OfTenant(db, TenantContext.Current(db, ctx), set);
    }

    public static IQueryable<T> OfTenant<T>(AppDatabase db, Tenant tenant, IQueryable<T> set) where T : class, ITenantOwned
    {
        return tenant == null ? set.Where(x => false) : Filter(set, tenant);
    }

    private static IQueryable<T> Filter<T>(IQueryable<T> set, Tenant tenant) where T : class, ITenantOwned
    {
        var x = System.Linq.Expressions.Expression.Parameter(typeof(T), "x");
        var property = System.Linq.Expressions.Expression.Property(x, typeof(T).GetProperty(nameof(ITenantOwned.Tenant)));
        var captured = System.Linq.Expressions.Expression.Field(System.Linq.Expressions.Expression.Constant(new Captured { Tenant = tenant }), nameof(Captured.Tenant));
        var body = System.Linq.Expressions.Expression.Equal(property, captured);
        return set.Where(System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(body, x));
    }

    public static IQueryable<DefaultActivity> Steps(IQueryable<DefaultActivity> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<InquirySource> InquirySources(IQueryable<InquirySource> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<DealSetting> DealSettings(IQueryable<DealSetting> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<StageCriterion> StageCriteria(IQueryable<StageCriterion> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<DealCriterion> DealCriteria(IQueryable<DealCriterion> set, AppDatabase db, IBusinessContext ctx)
    {
        var deals = Deals(db.DealSet, db, ctx).Select(d => d.Id);
        return Owned(set, db, ctx).Where(x => deals.Contains(x.Deal.Id));
    }
    public static IQueryable<PromptSetting> Prompts(IQueryable<PromptSetting> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<DocumentTemplate> DocumentTemplates(IQueryable<DocumentTemplate> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<Tag> Tags(IQueryable<Tag> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);

    public static IQueryable<Territory> Territories(IQueryable<Territory> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);

    public static IQueryable<OrderReading> OrderReadings(IQueryable<OrderReading> set, AppDatabase db, IBusinessContext ctx)
    {
        var deals = Deals(db.DealSet, db, ctx).Select(d => d.Id);
        return Owned(set, db, ctx).Where(x => deals.Contains(x.Deal.Id));
    }

    public static IQueryable<ProcessStageName> StageNames(IQueryable<ProcessStageName> set, AppDatabase db, IBusinessContext ctx)
    {
        var products = Products(db.ProductSet, db, ctx).Select(p => p.Id);
        return set.Where(x => products.Contains(x.Product.Id));
    }

    public static IQueryable<Machine> Machines(IQueryable<Machine> set, AppDatabase db, IBusinessContext ctx)
        => MachineUtils.Enabled(db, ctx) ? Owned(set, db, ctx) : set.Where(x => false);

    public static IQueryable<SalesOrder> SalesOrders(IQueryable<SalesOrder> set, AppDatabase db, IBusinessContext ctx)
    {
        if (!Closeveo.SalesOrders.Enabled(db, ctx)) return set.Where(x => false);
        var deals = Deals(db.DealSet, db, ctx);
        return Owned(set, db, ctx).Where(o => deals.Contains(o.Deal));
    }
    public static IQueryable<SalesTarget> SalesTargets(IQueryable<SalesTarget> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<ProductChat> ProductChats(IQueryable<ProductChat> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<ResearchReport> ResearchReports(IQueryable<ResearchReport> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<TextChat> TextChats(IQueryable<TextChat> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<AiUsage> AiUsages(IQueryable<AiUsage> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<AILog> AiLogs(IQueryable<AILog> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<EngineRun> EngineRuns(IQueryable<EngineRun> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);

    public static IQueryable<InquiryImportJob> InquiryImportJobs(IQueryable<InquiryImportJob> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = Owned(set, db, ctx);
        if (CanSeeAllDeals(db, ctx)) return q;
        var user = ctx.User;
        var products = ProductTeam.ProductIdsOf(db, MyAppUserId(db, ctx));
        return products.Count == 0
            ? q.Where(j => j.Owner != null && j.Owner.Account == user)
            : q.Where(j => (j.Owner != null && j.Owner.Account == user)
                || (j.InquirySource != null && j.InquirySource.Product != null && products.Contains(j.InquirySource.Product.Id)));
    }
    public static IQueryable<MailQueue> MailQueue(IQueryable<MailQueue> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<WebhookHistory> WebhookHistory(IQueryable<WebhookHistory> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<NumberSeries> NumberSeries(IQueryable<NumberSeries> set, AppDatabase db, IBusinessContext ctx) => Owned(set, db, ctx);
    public static IQueryable<TenantSubscription> Subscriptions(IQueryable<TenantSubscription> set, AppDatabase db, IBusinessContext ctx)
        => Operator.SeesAllTenants(db, ctx) ? set : Owned(set, db, ctx);
    public static IQueryable<TenantUsage> Usage(IQueryable<TenantUsage> set, AppDatabase db, IBusinessContext ctx)
        => Operator.SeesAllTenants(db, ctx) ? set : Owned(set, db, ctx);
    public static IQueryable<TenantInvite> Invites(IQueryable<TenantInvite> set, AppDatabase db, IBusinessContext ctx)
        => Operator.SeesAllTenants(db, ctx) ? set : Owned(set, db, ctx);

    public static IQueryable<Mailbox> Mailboxes(IQueryable<Mailbox> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = Owned(set, db, ctx);
        if (IsTechnical(ctx) || Access.CanManageConfig(ctx, db)) return q;
        var user = ctx.User;
        return q.Where(m => m.Owner.Account == user);
    }

    public static IQueryable<PriceTier> PriceTiers(IQueryable<PriceTier> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Product.Tenant == t);
    }

    public static IQueryable<PriceItem> PriceItems(IQueryable<PriceItem> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.PriceTier.Product.Tenant == t);
    }

    public static IQueryable<ProcessAnalysis> Analyses(IQueryable<ProcessAnalysis> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Product.Tenant == t);
    }

    public static IQueryable<ConfigurationVersion> ConfigurationVersions(IQueryable<ConfigurationVersion> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Product.Tenant == t);
    }

    public static IQueryable<ConfigProposal> ConfigProposals(IQueryable<ConfigProposal> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Product.Tenant == t);
    }

    public static IQueryable<ActivityRules> StepRules(IQueryable<ActivityRules> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.DefaultActivity.Tenant == t);
    }

    public static IQueryable<DocumentRule> DocumentRules(IQueryable<DocumentRule> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.DocumentTemplate.Tenant == t);
    }

    public static IQueryable<CustomerPrice> CustomerPrices(IQueryable<CustomerPrice> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Company != null && x.Company.Tenant == t);
    }

    public static IQueryable<AppUserEmailHistory> EmailHistory(IQueryable<AppUserEmailHistory> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        var q = set.Where(x => x.SourceMailbox.Tenant == t);
        if (IsTechnical(ctx) || Access.CanManageConfig(ctx, db)) return q;
        var user = ctx.User;
        return q.Where(x => x.User.Account == user);
    }

    public static IQueryable<ActivityProposal> Proposals(IQueryable<ActivityProposal> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => (x.Step.Deal != null && x.Step.Deal.Tenant == t)
                || (x.Step.Deal == null && x.Step.Tenant == t));
    }

    public static IQueryable<Deal> DealsOfTenant(IQueryable<Deal> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(d => false);
        return set.Where(d => d.Tenant == t);
    }

    private static Guid? MyAppUserId(AppDatabase db, IBusinessContext ctx) => UserUtils.CurrentAppUser(db, ctx?.User)?.Id;

    private static bool SeesUnowned(AppDatabase db, IBusinessContext ctx) => Access.RoleCode(db, ctx) != Access.RoleExternal;

    private static IQueryable<Deal> OwnOrTeam(IQueryable<Deal> q, AppDatabase db, IBusinessContext ctx)
    {
        var unowned = SeesUnowned(db, ctx);
        var user = ctx.User;
        var meId = MyAppUserId(db, ctx);
        return meId == null
            ? q.Where(d => (unowned && d.Owner == null) || d.Owner.Account == user)
            : q.Where(d => (unowned && d.Owner == null) || d.Owner.Account == user || d.Team.Any(u => u.Id == meId));
    }

    private static IQueryable<Deal> OwnTeamOrProduct(IQueryable<Deal> q, AppDatabase db, IBusinessContext ctx)
    {
        var unowned = SeesUnowned(db, ctx);
        var user = ctx.User;
        var meId = MyAppUserId(db, ctx);
        if (meId == null)
            return q.Where(d => (unowned && d.Owner == null) || d.Owner.Account == user);
        var products = ProductTeam.ProductIdsOf(db, meId);
        return products.Count == 0
            ? q.Where(d => (unowned && d.Owner == null) || d.Owner.Account == user || d.Team.Any(u => u.Id == meId))
            : q.Where(d => (unowned && d.Owner == null) || d.Owner.Account == user || d.Team.Any(u => u.Id == meId)
                || (d.Product != null && products.Contains(d.Product.Id)));
    }

    public static IQueryable<Deal> Deals(IQueryable<Deal> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = DealsOfTenant(set, db, ctx);
        if (CanSeeAllDeals(db, ctx)) return q;
        return OwnTeamOrProduct(q, db, ctx);
    }

    public static IQueryable<Deal> Deals(AppDatabase db, IBusinessContext ctx) => Deals(db.DealSet, db, ctx);

    public static IQueryable<Deal> DealOptions(IQueryable<Deal> set, AppDatabase db, IBusinessContext ctx, Deal keep)
        => DealOptions(set, db, ctx, keep, null);

    public static IQueryable<Deal> DealOptions(IQueryable<Deal> set, AppDatabase db, IBusinessContext ctx, Deal keep, Company company)
    {
        var options = Deals(set, db, ctx);
        if (company != null)
        {
            var companyId = company.Id;
            options = options.Where(d => d.Company != null && d.Company.Id == companyId);
        }
        if (keep == null)
            return options;
        var keepId = keep.Id;
        if (options.Any(d => d.Id == keepId))
            return options;

        var ids = options.Select(d => d.Id).ToList();
        ids.Add(keepId);
        return set.Where(d => ids.Contains(d.Id));
    }

    public static IQueryable<Deal> MyDeals(IQueryable<Deal> set, AppDatabase db, IBusinessContext ctx)
        => OwnOrTeam(DealsOfTenant(set, db, ctx), db, ctx);

    public const int WonOnKanbanDays = 90;

    public static IQueryable<Deal> KanbanDeals(IQueryable<Deal> set, AppDatabase db, IBusinessContext ctx, bool includeInquiries = false)
    {
        var query = Deals(set, db, ctx).Where(d => d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED);
        if (!includeInquiries)
            query = query.Where(d => d.DealStage != DealStage._0NONE);
        var since = DateTime.Today.AddDays(-WonOnKanbanDays);
        var wonLately = db.DealStageLogSet.Where(l => l.Deal != null && l.ToStage == DealStage._7WON && l.DateCreated >= since)
          .Select(l => l.Deal.Id);
        query = query.Where(d => d.DealStage != DealStage._7WON || d.DateCreated >= since || wonLately.Contains(d.Id));
        return query
          .Include(d => d.Activities.Where(a => (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
              && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM)))
          .Include(d => d.Contact)
          .Include(d => d.Product)

          .Include(d => d.Tags)
          .Include(d => d.Team)
          .AsSplitQuery();
    }

    public static IQueryable<GeneratedDocument> Documents(IQueryable<GeneratedDocument> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = Owned(set, db, ctx);
        if (CanSeeAllDeals(db, ctx)) return q;
        var unowned = SeesUnowned(db, ctx);
        var user = ctx.User;
        var meId = MyAppUserId(db, ctx);

        if (meId == null)
            return q.Where(g => g.Deal == null
                || (g.Deal != null && ((unowned && g.Deal.Owner == null) || g.Deal.Owner.Account == user)));
        var products = ProductTeam.ProductIdsOf(db, meId);
        return products.Count == 0
            ? q.Where(g => (g.Owner != null && g.Owner.Id == meId)
                || g.Deal == null
                || (g.Deal != null && ((unowned && g.Deal.Owner == null) || g.Deal.Owner.Account == user || g.Deal.Team.Any(u => u.Id == meId))))
            : q.Where(g => (g.Owner != null && g.Owner.Id == meId)
                || g.Deal == null
                || (g.Deal != null && ((unowned && g.Deal.Owner == null) || g.Deal.Owner.Account == user || g.Deal.Team.Any(u => u.Id == meId)
                    || (g.Deal.Product != null && products.Contains(g.Deal.Product.Id)))));
    }

    public static IQueryable<Company> CompaniesOfTenant(IQueryable<Company> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(c => false);
        return set.Where(c => c.Tenant == t);
    }

    public static IQueryable<Company> Companies(IQueryable<Company> set, AppDatabase db, IBusinessContext ctx)
        => CompaniesOfTenant(set, db, ctx);

    public static IQueryable<Company> Companies(AppDatabase db, IBusinessContext ctx) => Companies(db.CompanySet, db, ctx);

    public static IQueryable<Contact> Contacts(IQueryable<Contact> set, AppDatabase db, IBusinessContext ctx)
        => Owned(set, db, ctx);

    public static IQueryable<Contact> Contacts(AppDatabase db, IBusinessContext ctx) => Contacts(db.ContactSet, db, ctx);

    public static IQueryable<Activity> ActivitiesOfTenant(IQueryable<Activity> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(a => false);
        return set.Where(a => (a.Deal != null && a.Deal.Tenant == t)
                || (a.Deal == null && a.Tenant == t));
    }

    public static IQueryable<Activity> Activities(IQueryable<Activity> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = ActivitiesOfTenant(set, db, ctx);
        if (!CanSeeAllActivities(db, ctx))
            q = MineOrTeam(q, db, ctx);
        return WithPreferences(q, db, ctx);
    }

    private static IQueryable<Activity> MineOrTeam(IQueryable<Activity> q, AppDatabase db, IBusinessContext ctx)
    {
        var user = ctx.User;
        var meId = MyAppUserId(db, ctx);
        return meId == null
            ? q.Where(a => a.AssignedTo.Account == user || a.AssignedTo == null)
            : q.Where(a => a.AssignedTo.Account == user || a.AssignedTo == null || a.Team.Any(u => u.Id == meId));
    }

    public static IQueryable<Activity> Activities(AppDatabase db, IBusinessContext ctx) => Activities(db.ActivitySet, db, ctx);

    public static IQueryable<Activity> VisibleHistory(IQueryable<Activity> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = ActivitiesOfTenant(set, db, ctx);
        if (CanSeeAllActivities(db, ctx)) return q;
        var unowned = SeesUnowned(db, ctx);
        var user = ctx.User;
        var meId = MyAppUserId(db, ctx);
        if (CanSeeAllDeals(db, ctx))
            return meId == null
                ? q.Where(a => a.Deal != null || a.AssignedTo == null || a.AssignedTo.Account == user)
                : q.Where(a => a.Deal != null || a.AssignedTo == null || a.AssignedTo.Account == user || a.Team.Any(u => u.Id == meId));
        if (meId == null)
            return q.Where(a => a.AssignedTo == null || a.AssignedTo.Account == user
                || (a.Deal != null && ((unowned && a.Deal.Owner == null) || a.Deal.Owner.Account == user)));
        var products = ProductTeam.ProductIdsOf(db, meId);
        return products.Count == 0
            ? q.Where(a => a.AssignedTo == null || a.AssignedTo.Account == user || a.Team.Any(u => u.Id == meId)
                || (a.Deal != null && ((unowned && a.Deal.Owner == null) || a.Deal.Owner.Account == user || a.Deal.Team.Any(u => u.Id == meId))))
            : q.Where(a => a.AssignedTo == null || a.AssignedTo.Account == user || a.Team.Any(u => u.Id == meId)
                || (a.Deal != null && ((unowned && a.Deal.Owner == null) || a.Deal.Owner.Account == user || a.Deal.Team.Any(u => u.Id == meId)
                    || (a.Deal.Product != null && products.Contains(a.Deal.Product.Id)))));
    }

    public static IQueryable<Activity> MyActivities(IQueryable<Activity> set, AppDatabase db, IBusinessContext ctx)
      => WithPreferences(MineOfTenant(set, db, ctx), db, ctx);

    public static IQueryable<Activity> MineOfTenant(IQueryable<Activity> set, AppDatabase db, IBusinessContext ctx)
        => MineOrTeam(ActivitiesOfTenant(set, db, ctx), db, ctx);

    private static IQueryable<Activity> WithPreferences(IQueryable<Activity> q, AppDatabase db, IBusinessContext ctx)
      => IsTechnical(ctx) ? q : VisibilityScope.Apply(q, VisibilityScope.PreferencesOf(db, ctx));

    public static IQueryable<Activity> WithoutSystemSteps(IQueryable<Activity> activities)
      => activities.Where(a => a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM);

    public static IQueryable<DealItem> DealItems(IQueryable<DealItem> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Deal.Tenant == t);
    }

    public static IQueryable<Attachment> Attachments(IQueryable<Attachment> set, AppDatabase db, IBusinessContext ctx)
        => Owned(set, db, ctx);

    public static IQueryable<Attachment> VisibleAttachments(IQueryable<Attachment> set, AppDatabase db, IBusinessContext ctx)
    {
        var q = Attachments(set, db, ctx);
        if (ctx?.User == null) return q.Where(x => false);
        if (IsTechnical(ctx)) return q;
        var deals = Deals(db.DealSet, db, ctx);
        var activities = VisibleHistory(db.ActivitySet, db, ctx);

        return q.Where(x => (x.Deal == null && x.Activity == null)
            || (x.Deal != null && deals.Any(d => d.Id == x.Deal.Id))
            || (x.Activity != null && activities.Any(a => a.Id == x.Activity.Id)));
    }

    public static bool CanViewAttachment(AppDatabase db, IBusinessContext ctx, Attachment attachment)
    {
        if (attachment == null) return false;
        if (!InTenant(db, ctx, attachment.Tenant ?? attachment.Deal?.Tenant ?? attachment.Activity?.Tenant)) return false;
        if (IsTechnical(ctx) || (attachment.Deal == null && attachment.Activity == null)) return true;
        return (attachment.Deal != null && CanViewDeal(db, ctx, attachment.Deal))
            || (attachment.Activity != null && CanViewActivity(db, ctx, attachment.Activity));
    }

    public static IQueryable<DealStageLog> DealStageLogs(IQueryable<DealStageLog> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Deal != null && x.Deal.Tenant == t);
    }

    public static IQueryable<ActivityMetric> ActivityMetrics(IQueryable<ActivityMetric> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Activity != null && ((x.Activity.Deal != null && x.Activity.Deal.Tenant == t) || (x.Activity.Deal == null && x.Activity.Tenant == t)));
    }

    public static IQueryable<Product> Products(IQueryable<Product> set, AppDatabase db, IBusinessContext ctx)
        => Owned(set, db, ctx);

    public static IQueryable<Product> Products(AppDatabase db, IBusinessContext ctx) => Products(db.ProductSet, db, ctx);

    public static IQueryable<ErpTarget> ErpTargets(IQueryable<ErpTarget> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Tenant == t);
    }

    public static IQueryable<ErpLink> ErpLinks(IQueryable<ErpLink> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(x => false);
        return set.Where(x => x.Tenant == t);
    }

    public static IQueryable<AppUser> Users(IQueryable<AppUser> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(u => false);
        var now = DateTime.Now;
        return set.Where(u => db.TenantMembershipSet.Any(m => m.User == u && m.Tenant == t && m.Active
            && (m.ExpiresAt == null || m.ExpiresAt > now)));
    }

    public static IQueryable<AppUser> People(IQueryable<AppUser> set, AppDatabase db, IBusinessContext ctx)
    {
        var people = Users(set, db, ctx);
        if (!HidesVendorAdmins(db, ctx)) return people;
        var admins = VendorAdminIds();
        return admins.Count == 0 ? people : people.Where(u => u.Account == null || !admins.Contains(u.Account.Id));
    }

    public static IQueryable<TenantMembership> PeopleMemberships(IQueryable<TenantMembership> set, AppDatabase db, IBusinessContext ctx)
    {
        if (!HidesVendorAdmins(db, ctx)) return set;
        var admins = VendorAdminIds();
        return admins.Count == 0 ? set : set.Where(m => m.User == null || m.User.Account == null || !admins.Contains(m.User.Account.Id));
    }

    public static bool HidesVendorAdmins(AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User == null || TenantContext.IsTechnical(ctx)) return false;
        if (IsVendorAdmin(ctx.User)) return false;
        var current = TenantContext.Current(db, ctx);
        if (current == null) return false;
        var op = Operator.TenantOf(db);
        return op == null || op.Id != current.Id;
    }

    public static bool IsVendorAdmin(BusinessUser user)
    {
        try { return Operator.HasOperatorClaim(user); }
        catch (Exception) { return false; }
    }

    public static List<Guid> VendorAdminIds()
    {
        try
        {
            return App.Security.Users.ToList()
                .Where(u => Operator.HasOperatorClaim(u))
                .Select(u => u.Id).ToList();
        }
        catch (Exception) { return new List<Guid>(); }
    }

    public static IQueryable<Tenant> Tenants(IQueryable<Tenant> set, AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User == null) return set.Where(t => false);
        if (Operator.SeesAllTenants(db, ctx)) return set;
        var user = ctx.User;
        return set.Where(t => db.TenantMembershipSet.Any(m => m.Tenant == t && m.User.Account == user && m.Active));
    }

    public static IQueryable<Tenant> MyTenants(IQueryable<Tenant> set, AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User == null) return set.Where(t => false);
        var user = ctx.User;
        return set.Where(t => t.Active && db.TenantMembershipSet.Any(m => m.Tenant == t && m.User.Account == user && m.Active));
    }

    public static IQueryable<TenantMembership> Memberships(IQueryable<TenantMembership> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (Operator.SeesAllTenants(db, ctx)) return set;
        return t == null ? set.Where(m => false) : set.Where(m => m.Tenant == t);
    }

    public static IQueryable<TenantModule> Integrations(IQueryable<TenantModule> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (Operator.SeesAllTenants(db, ctx)) return set;
        return t == null ? set.Where(x => false) : set.Where(x => x.Tenant == t);
    }

    public static IQueryable<ApiToken> Tokens(IQueryable<ApiToken> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (Operator.SeesAllTenants(db, ctx)) return set;
        return t == null ? set.Where(x => false) : set.Where(x => x.Tenant == t);
    }

    public static IQueryable<Role> Roles(IQueryable<Role> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (Operator.SeesAllTenants(db, ctx)) return set;
        return t == null ? set.Where(x => false) : set.Where(x => x.Tenant == t);
    }

    public static bool CanView(AppDatabase db, IBusinessContext ctx, ITenantOwned record)
    {
        switch (record)
        {
            case null: return false;
            case Deal d: return CanViewDeal(db, ctx, d);
            case Company c: return CanViewCompany(db, ctx, c);
            case Activity a: return CanViewActivity(db, ctx, a);
            case Contact c: return CanView(db, ctx, c);
            case GeneratedDocument g: return CanViewDocument(db, ctx, g);
            case Attachment a: return CanViewAttachment(db, ctx, a);
            case Machine m: return MachineUtils.Enabled(db, ctx) && InTenant(db, ctx, m.Tenant);
            case SalesOrder so: return Closeveo.SalesOrders.Enabled(db, ctx) && so.Deal != null && CanViewDeal(db, ctx, so.Deal);
            case OrderReading o: return o.Deal != null && CanViewDeal(db, ctx, o.Deal);
            case DealCriterion dc: return dc.Deal != null && CanViewDeal(db, ctx, dc.Deal);
            case AiDaySummary s: return InTenant(db, ctx, s.Tenant) && SameUser(s.User?.Account, ctx);
            case InquiryImportJob j: return InTenant(db, ctx, j.Tenant) && (CanSeeAllDeals(db, ctx) || SameUser(j.Owner?.Account, ctx)
                || (j.InquirySource != null && ProductTeam.IsMember(j.InquirySource.Product, ctx)));
            case Mailbox m: return InTenant(db, ctx, m.Tenant) && (IsTechnical(ctx) || Access.CanManageConfig(ctx, db) || SameUser(m.Owner?.Account, ctx));
            default: return InTenant(db, ctx, record.Tenant);
        }
    }

    public static bool CanView(AppDatabase db, IBusinessContext ctx, Contact contact)
        => contact != null && InTenant(db, ctx, contact.Tenant);

    public static bool CanViewDeal(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null) return false;
        if (!InTenant(db, ctx, deal.Tenant)) return false;
        return CanSeeAllDeals(db, ctx) || (deal.Owner == null ? SeesUnowned(db, ctx) : SameUser(deal.Owner.Account, ctx)) || RecordTeam.IsMember(deal, ctx)
            || ProductTeam.IsMember(deal.Product, ctx);
    }

    public static bool CanViewDocument(AppDatabase db, IBusinessContext ctx, GeneratedDocument document)
    {
        if (document == null) return false;
        if (!InTenant(db, ctx, document.Tenant ?? document.Deal?.Tenant)) return false;
        if (document.Owner != null && SameUser(document.Owner.Account, ctx)) return true;
        return document.Deal == null || CanViewDeal(db, ctx, document.Deal);
    }

    public static bool CanViewCompany(AppDatabase db, IBusinessContext ctx, Company company)
        => company != null && InTenant(db, ctx, company.Tenant);

    public static bool CanDeleteFromAddressBook(AppDatabase db, IBusinessContext ctx)
        => IsTechnical(ctx) || CanSeeAllDeals(db, ctx) || Access.Can(ctx, db, Permission.MembersManage);

    public static bool CanViewActivity(AppDatabase db, IBusinessContext ctx, Activity activity)
    {
        if (activity == null) return false;
        var tenant = activity.Deal != null ? activity.Deal.Tenant : activity.Tenant;
        if (!InTenant(db, ctx, tenant)) return false;
        if (CanSeeAllActivities(db, ctx) || activity.AssignedTo == null || SameUser(activity.AssignedTo.Account, ctx)) return true;
        if (RecordTeam.IsMember(activity, ctx)) return true;
        return activity.Deal != null && CanViewDeal(db, ctx, activity.Deal);
    }

    public static bool CanViewUser(AppDatabase db, IBusinessContext ctx, AppUser user)
    {
        if (user == null) return false;
        if (IsTechnical(ctx) || Operator.SeesAllTenants(db, ctx) || ctx.User == user.Account) return true;
        if (!Access.CanManageConfig(ctx, db)) return false;
        var id = user.Id;
        return Users(db.AppUserSet, db, ctx).Any(x => x.Id == id);
    }

    public static bool CanEditShared(AppDatabase db, IBusinessContext ctx)
        => IsTechnical(ctx) || Operator.Is(db, ctx);

    public static bool CanUse(AppDatabase db, IBusinessContext ctx, params object[] records)
    {
        AmbientUser.Remember(ctx);
        if (IsTechnical(ctx) || Operator.SeesAllTenants(db, ctx)) return true;
        foreach (var record in records ?? Array.Empty<object>())
            if (!Uses(db, ctx, record)) return false;
        return true;
    }

    private static bool Uses(AppDatabase db, IBusinessContext ctx, object record)
    {
        switch (record)
        {
            case null:
                return true;
            case string _:
                return true;
            case System.Collections.IEnumerable many:
                foreach (var one in many)
                    if (!Uses(db, ctx, one)) return false;
                return true;
            case AppUser user:
                var userId = user.Id;
                return Users(db.AppUserSet, db, ctx).Any(x => x.Id == userId);
            case Tenant tenant:
                var tenantId = tenant.Id;
                return Tenants(db.TenantSet, db, ctx).Any(x => x.Id == tenantId);
            case TenantMembership membership:
                return membership.Tenant != null && InTenant(db, ctx, membership.Tenant);
            case TenantModule integration:
                return integration.Tenant != null && InTenant(db, ctx, integration.Tenant);
            case ApiToken token:
                return token.Tenant != null && InTenant(db, ctx, token.Tenant);
            case Role role:
                return InTenant(db, ctx, role.Tenant);
            case Product product:
                return InTenant(db, ctx, product.Tenant);
            case Activity activity:
                return InTenant(db, ctx, activity.Deal?.Tenant ?? activity.Tenant);
            case Contact contact:
                return CanView(db, ctx, contact);
            case Attachment attachment:
                return InTenant(db, ctx, attachment.Tenant ?? attachment.Deal?.Tenant ?? attachment.Activity?.Tenant);
            case GeneratedDocument document:
                return InTenant(db, ctx, document.Tenant ?? document.Deal?.Tenant);
            case DealCriterion dealCriterion:
                return dealCriterion.Deal != null && InTenant(db, ctx, dealCriterion.Tenant ?? dealCriterion.Deal.Tenant);
            case ITenantOwned owned:
                return InTenant(db, ctx, owned.Tenant);

            case ActivityRules rules: return rules.DefaultActivity != null && Uses(db, ctx, rules.DefaultActivity);
            case DocumentRule documentRule: return documentRule.DocumentTemplate != null && Uses(db, ctx, documentRule.DocumentTemplate);
            case PriceTier tier: return tier.Product != null && Uses(db, ctx, tier.Product);
            case PriceItem item: return item.PriceTier != null && Uses(db, ctx, item.PriceTier);
            case ProcessStageName stageName: return stageName.Product != null && Uses(db, ctx, stageName.Product);
            case ProcessAnalysis analysis: return analysis.Product != null && Uses(db, ctx, analysis.Product);
            case ConfigurationVersion version: return version.Product != null && Uses(db, ctx, version.Product);
            case ConfigProposal proposal: return proposal.Product != null && Uses(db, ctx, proposal.Product);
            case DealItem dealItem: return dealItem.Deal != null && Uses(db, ctx, dealItem.Deal);
            case SalesOrderLine orderLine: return orderLine.SalesOrder != null && Uses(db, ctx, orderLine.SalesOrder);
            case DealStageLog log: return log.Deal != null && Uses(db, ctx, log.Deal);

            case ActivityProposal activityProposal: return activityProposal.Step != null ? Uses(db, ctx, activityProposal.Step) : activityProposal.Activity != null ? Uses(db, ctx, activityProposal.Activity) : activityProposal.Deal != null && Uses(db, ctx, activityProposal.Deal);
            case ActivityMetric metric: return metric.Activity != null && Uses(db, ctx, metric.Activity);
            case AppUserEmailHistory mail: return mail.SourceMailbox != null ? Uses(db, ctx, mail.SourceMailbox) : mail.User != null && Uses(db, ctx, mail.User);
            case CustomerPrice price: return price.Company != null && Uses(db, ctx, price.Company);
            case OutlookSubscription subscription: return subscription.User != null && Uses(db, ctx, subscription.User);

            case AresCompany candidate: return candidate.Company == null || Uses(db, ctx, candidate.Company);

            case AIModel _:
            case DocumentType _:
                return true;
            default:

                return false;
        }
    }

    public static bool InTenant(AppDatabase db, IBusinessContext ctx, Tenant tenant)
        => tenant != null && TenantContext.Current(db, ctx)?.Id == tenant.Id;

    private static bool SameUser(BusinessUser account, IBusinessContext ctx)
        => account != null && ctx?.User != null && account.Id == ctx.User.Id;
}
