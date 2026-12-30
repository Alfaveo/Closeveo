namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class AiScope
{

    private static Guid? NewIn(AppDatabase db, IBusinessContext ctx)
        => ctx?.User == null ? null : TenantContext.Current(db, ctx)?.Id;

    public static IQueryable<Deal> Deals(AppDatabase db, IBusinessContext ctx, IQueryable<Deal> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var ids = Scope.Deals(db.DealSet, db, ctx).Select(x => x.Id).ToList();
        var newIn = NewIn(db, ctx);
        return set.Where(x => ids.Contains(x.Id) || (newIn != null && (x.Tenant == null || x.Tenant.Id == newIn) && !db.DealSet.Any(o => o.Id == x.Id)));
    }

    public static IQueryable<Activity> Activities(AppDatabase db, IBusinessContext ctx, IQueryable<Activity> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var ids = ActivityIds(db, ctx);
        var newIn = NewIn(db, ctx);
        return set.Where(x => ids.Contains(x.Id) || (newIn != null && (x.Tenant == null || x.Tenant.Id == newIn) && !db.ActivitySet.Any(o => o.Id == x.Id)));
    }

    private static List<Guid> ActivityIds(AppDatabase db, IBusinessContext ctx)
        => VisibilityScope.VisibleFor(db, ctx, Scope.VisibleHistory(db.ActivitySet, db, ctx)).Select(x => x.Id).ToList();

    public static IQueryable<Company> Companies(AppDatabase db, IBusinessContext ctx, IQueryable<Company> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var ids = Scope.Companies(db.CompanySet, db, ctx).Select(x => x.Id).ToList();
        var newIn = NewIn(db, ctx);
        return set.Where(x => ids.Contains(x.Id) || (newIn != null && (x.Tenant == null || x.Tenant.Id == newIn) && !db.CompanySet.Any(o => o.Id == x.Id)));
    }

    public static IQueryable<Contact> Contacts(AppDatabase db, IBusinessContext ctx, IQueryable<Contact> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var ids = Scope.Contacts(db.ContactSet, db, ctx).Select(x => x.Id).ToList();
        var newIn = NewIn(db, ctx);
        return set.Where(x => ids.Contains(x.Id) || (newIn != null && (x.Tenant == null || x.Tenant.Id == newIn) && !db.ContactSet.Any(o => o.Id == x.Id)));
    }

    public static IQueryable<Machine> Machines(AppDatabase db, IBusinessContext ctx, IQueryable<Machine> set)
    {
        if (ctx?.User == null || !MachineUtils.Enabled(db, ctx)) return set.Where(x => false);
        var ids = Scope.Machines(db.MachineSet, db, ctx).Select(x => x.Id).ToList();
        var newIn = NewIn(db, ctx);
        return set.Where(x => ids.Contains(x.Id) || (newIn != null && (x.Tenant == null || x.Tenant.Id == newIn) && !db.MachineSet.Any(o => o.Id == x.Id)));
    }

    public static IQueryable<ProcessStageName> StageNames(AppDatabase db, IBusinessContext ctx, IQueryable<ProcessStageName> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        return Scope.StageNames(set, db, ctx);
    }

    public static IQueryable<DealItem> DealItems(AppDatabase db, IBusinessContext ctx, IQueryable<DealItem> set)
    {
        if (ctx?.User == null || !Access.Can(ctx, db, Permission.PricesView)) return set.Where(x => false);
        var deals = Scope.Deals(db.DealSet, db, ctx).Select(x => x.Id).ToList();
        return set.Where(x => deals.Contains(x.Deal.Id));
    }

    public static IQueryable<DealStageLog> DealStageLogs(AppDatabase db, IBusinessContext ctx, IQueryable<DealStageLog> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var deals = Scope.Deals(db.DealSet, db, ctx).Select(x => x.Id).ToList();
        return set.Where(x => x.Deal != null && deals.Contains(x.Deal.Id));
    }

    public static IQueryable<GeneratedDocument> Documents(AppDatabase db, IBusinessContext ctx, IQueryable<GeneratedDocument> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var ids = Scope.Documents(db.GeneratedDocumentSet, db, ctx).Select(x => x.Id).ToList();
        var newIn = NewIn(db, ctx);
        return set.Where(x => ids.Contains(x.Id) || (newIn != null && (x.Tenant == null || x.Tenant.Id == newIn) && !db.GeneratedDocumentSet.Any(o => o.Id == x.Id)));
    }

    public static IQueryable<DocumentTemplate> DocumentTemplates(AppDatabase db, IBusinessContext ctx, IQueryable<DocumentTemplate> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        return Scope.DocumentTemplates(set, db, ctx).Where(x => !x.Archived);
    }

    public static IQueryable<Attachment> Attachments(AppDatabase db, IBusinessContext ctx, IQueryable<Attachment> set)
    {
        if (ctx?.User == null) return set.Where(x => false);
        var deals = Scope.Deals(db.DealSet, db, ctx).Select(x => x.Id).ToList();
        var activities = ActivityIds(db, ctx);
        return Scope.Attachments(set, db, ctx)
            .Where(x => (x.Deal != null && deals.Contains(x.Deal.Id)) || (x.Activity != null && activities.Contains(x.Activity.Id)));
    }

    public static bool MayWrite(AppDatabase db, IBusinessContext ctx) => Access.MayWrite(ctx, db);

    public static bool MayCreateActivity(AppDatabase db, IBusinessContext ctx, Activity activity)
    {
        if (!MayWrite(db, ctx)) return false;
        if (activity == null || activity.Type == ActivityType.API) return false;
        if (IsDocumentActivity(activity)) return false;
        var template = activity.DefaultActivity;
        if (template == null) return true;
        return template.StepOperation != StepOperation.API_CALL && template.DefaultActivityState != ActivityState.SEND;
    }

    public static bool IsDocumentActivity(Activity activity)
    {
        if (activity == null) return false;
        var template = activity.DefaultActivity;
        return activity.Type == ActivityType.Document
            || (template != null && (template.Type == ActivityType.Document || template.StepOperation == StepOperation.DOCUMENT_FILL));
    }

    public static bool MayCreateDocument(AppDatabase db, IBusinessContext ctx, GeneratedDocument document)
    {
        if (!MayWrite(db, ctx) || document == null) return false;
        var deal = document.Deal;
        var template = document.DocumentTemplate;
        if (deal == null) return false;
        if (!TemplateFitsDeal(template, deal) || !ContactFitsDeal(document.Contact, deal)) return false;
        var dealId = deal.Id;
        var templateId = template.Id;
        return Scope.Deals(db.DealSet, db, ctx).Any(d => d.Id == dealId)
            && Scope.DocumentTemplates(db.DocumentTemplateSet, db, ctx).Any(t => t.Id == templateId);
    }

    public static bool TemplateFitsDeal(DocumentTemplate template, Deal deal)
        => template != null && deal != null && !template.Archived
           && (template.Product == null || (deal.Product != null && template.Product.Id == deal.Product.Id));

    public static bool ContactFitsDeal(Contact contact, Deal deal)
    {
        if (contact == null) return true;
        if (deal == null) return false;
        return (deal.Contact != null && deal.Contact.Id == contact.Id)
            || (deal.Company != null && contact.Company != null && contact.Company.Id == deal.Company.Id);
    }

    public static bool IsNewDocument(AppDatabase db, GeneratedDocument document)
    {
        if (document == null) return false;
        var id = document.Id;
        return !db.GeneratedDocumentSet.Any(d => d.Id == id);
    }

    public static bool IsNewActivity(AppDatabase db, Activity activity) => activity != null && !IsStored(db, activity);

    public static bool MayUpdateActivity(AppDatabase db, IBusinessContext ctx, Activity activity)
        => MayWrite(db, ctx) && activity != null && !IsInExternalCalendar(activity) && !RunsByItself(activity);

    public static bool MayEditActivityDescription(Activity activity)
        => activity != null
           && activity.ActivityState != ActivityState.AI
           && activity.ActivityState != ActivityState.SEND
           && activity.Type != ActivityType.IncomingEmail;

    public static bool MayEditEmailDraft(Activity activity)
        => activity != null && activity.Type == ActivityType.OutgoingEmail
           && (activity.ActivityState == null || activity.ActivityState == ActivityState.NEW);

    private static bool IsInExternalCalendar(Activity activity)
        => !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId);

    private static bool RunsByItself(Activity activity)
    {
        var template = activity.DefaultActivity;
        return activity.Type == ActivityType.API
               || (template != null && (template.StepOperation == StepOperation.API_CALL || template.DefaultActivityState == ActivityState.SEND));
    }

    public static bool MayEditDealStage(AppDatabase db, Deal deal)
        => deal != null && IsStoredDeal(db, deal) && MayChangeDealStage(db, deal);

    private static bool IsStoredDeal(AppDatabase db, Deal deal)
    {
        var id = deal.Id;
        return db.DealSet.Any(d => d.Id == id);
    }

    public static bool MaySeeUserEmail(AppDatabase db, IBusinessContext ctx, AppUser user)
        => user != null && Scope.CanViewUser(db, ctx, user);

    public static bool MayChangeDealStage(AppDatabase db, Deal deal)
    {
        if (deal == null || DealSplitMerge.IsMerged(deal)) return false;
        try
        {
            var target = ErpTargets.ForDeal(db, deal);
            return target == null || !target.AutoExportOnWon;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsStored(AppDatabase db, Activity activity)
    {
        var id = activity.Id;
        return db.ActivitySet.Any(a => a.Id == id);
    }
}
