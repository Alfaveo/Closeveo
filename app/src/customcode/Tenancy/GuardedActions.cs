namespace Closeveo;

using System;
using System.Linq;

public static class GuardedActions
{
    public sealed class Outcome
    {
        public bool Success;
        public string Message = "";
        public static Outcome From(FlowErpExporter.ManualExportResult r) => new Outcome { Success = r.Success, Message = r.Message };
        public static Outcome Refused(string message) => new Outcome { Success = false, Message = message };
    }

    public static Outcome ExportDeal(AppDatabase db, IBusinessContext ctx, Deal deal)
        => Guard(db, ctx, Permission.ErpExport, deal?.Tenant, deal, () => Outcome.From(FlowErpExporter.ExportDealWithAudit(db, deal)));

    public static Outcome CancelDeal(AppDatabase db, IBusinessContext ctx, Deal deal)
        => Guard(db, ctx, Permission.OrderCancel, deal?.Tenant, deal, () => Outcome.From(FlowErpExporter.CancelDeal(db, deal)));

    public static Outcome Invoice(AppDatabase db, IBusinessContext ctx, Deal deal, string operation)
        => Guard(db, ctx, Permission.InvoiceIssue, deal?.Tenant, deal, () => Outcome.From(FlowErpExporter.Invoice(db, deal, operation)));

    public static Outcome SyncCompany(AppDatabase db, IBusinessContext ctx, Company company)
        => Guard(db, ctx, Permission.ErpExport, company?.Tenant, company, () => Outcome.From(FlowErpExporter.SyncCompany(db, company)));

    public static Outcome ConfirmApiStep(AppDatabase db, IBusinessContext ctx, Activity activity)
    {
        var tenant = activity?.Deal != null ? activity.Deal.Tenant : activity?.Tenant;
        return Guard(db, ctx, Permission.ApiStepConfirm, tenant, activity, () =>
        {
            var r = ApiStepRunner.Confirm(db, activity);
            return new Outcome { Success = r.Outcome != StepRunner.StepOutcome.Failed, Message = r.Message };
        });
    }

    public static bool CanOn(AppDatabase db, IBusinessContext ctx, Permission p, ITenantOwned record)
    {
        if (record == null) return false;
        var tenant = record.Tenant;
        return Access.CanOn(ctx, db, p, tenant) && (TenantContext.IsTechnical(ctx) || Scope.CanView(db, ctx, record));
    }

    private static Outcome Guard(AppDatabase db, IBusinessContext ctx, Permission p, Tenant tenant, ITenantOwned record, Func<Outcome> run)
    {
        if (record == null)
            return Outcome.Refused(App.Translations.Tenancy.ThereRecordAct);
        if (!Access.CanOn(ctx, db, p, tenant))
            return Outcome.Refused(Access.Refusal(p));
        if (!TenantContext.IsTechnical(ctx) && !Scope.CanView(db, ctx, record))
            return Outcome.Refused(App.Translations.Tenancy.YouCannotSeeRecordBelongs);
        return run();
    }
}
