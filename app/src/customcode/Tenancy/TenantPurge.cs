namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class TenantPurge
{
    private const int Batch = 200;

    private sealed class Step
    {
        public string Name;
        public Func<AppDatabase, Tenant, int> Count;
        public Func<AppDatabase, Tenant, int> Delete;
    }

    private static Step S<T>(string name, Func<AppDatabase, Tenant, IQueryable<T>> rows, Action<AppDatabase, T> delete) where T : class
        => new Step
        {
            Name = name,
            Count = (db, t) => rows(db, t).Count(),
            Delete = (db, t) =>
            {
                var total = 0;
                for (var round = 0; round < 10000; round++)
                {
                    var batch = rows(db, t).Take(Batch).ToList();
                    if (batch.Count == 0) break;
                    foreach (var x in batch) delete(db, x);
                    db.SaveChangesWithoutEventPropagation();
                    total += batch.Count;
                }
                return total;
            },
        };

    private static readonly Step[] Steps =
    {
        S("activity metrics", (db, t) => db.ActivityMetricSet.Where(x => x.Activity != null && x.Activity.Tenant == t), (db, x) => db.ActivityMetricSet.Delete(x)),
        S("activity proposals", (db, t) => db.ActivityProposalSet.Where(x => x.Step.Tenant == t), (db, x) => db.ActivityProposalSet.Delete(x)),
        S("text chats", (db, t) => db.TextChatSet.Where(x => x.Tenant == t), (db, x) => db.TextChatSet.Delete(x)),
        S("attachments", (db, t) => db.AttachmentSet.Where(x => x.Tenant == t), (db, x) => db.AttachmentSet.Delete(x)),
        S("deal stage log", (db, t) => db.DealStageLogSet.Where(x => x.Deal != null && x.Deal.Tenant == t), (db, x) => db.DealStageLogSet.Delete(x)),
        S("deal criteria", (db, t) => db.DealCriterionSet.Where(x => x.Tenant == t || (x.Deal != null && x.Deal.Tenant == t)), (db, x) => db.DealCriterionSet.Delete(x)),
        S("deal items", (db, t) => db.DealItemSet.Where(x => x.Deal.Tenant == t), (db, x) => db.DealItemSet.Delete(x)),
        S("e-mail history", (db, t) => db.AppUserEmailHistorySet.Where(x => x.SourceMailbox.Tenant == t), (db, x) => db.AppUserEmailHistorySet.Delete(x)),
        S("mail queue", (db, t) => db.MailQueueSet.Where(x => x.Tenant == t), (db, x) => db.MailQueueSet.Delete(x)),
        S("engine runs", (db, t) => db.EngineRunSet.Where(x => x.Tenant == t), (db, x) => db.EngineRunSet.Delete(x)),
        S("webhook history", (db, t) => db.WebhookHistorySet.Where(x => x.Tenant == t), (db, x) => db.WebhookHistorySet.Delete(x)),
        S("AI usage", (db, t) => db.AiUsageSet.Where(x => x.Tenant == t), (db, x) => db.AiUsageSet.Delete(x)),
        S("AI log", (db, t) => db.AILogSet.Where(x => x.Tenant == t), (db, x) => db.AILogSet.Delete(x)),
        S("documents", (db, t) => db.GeneratedDocumentSet.Where(x => x.Tenant == t), (db, x) => db.GeneratedDocumentSet.Delete(x)),
        S("ERP ledger", (db, t) => db.ErpLinkSet.Where(x => x.Tenant == t), (db, x) => db.ErpLinkSet.Delete(x)),
        S("activities", (db, t) => db.ActivitySet.Where(x => x.Tenant == t), (db, x) => db.ActivitySet.Delete(x)),
        S("customer prices", (db, t) => db.CustomerPriceSet.Where(x => x.Company != null && x.Company.Tenant == t), (db, x) => db.CustomerPriceSet.Delete(x)),
        S("research", (db, t) => db.ResearchReportSet.Where(x => x.Tenant == t), (db, x) => db.ResearchReportSet.Delete(x)),
        S("deals", (db, t) => db.DealSet.Where(x => x.Tenant == t), (db, x) => db.DealSet.Delete(x)),
        S("inquiry import jobs", (db, t) => db.InquiryImportJobSet.Where(x => x.Tenant == t), (db, x) => db.InquiryImportJobSet.Delete(x)),
        S("contacts", (db, t) => db.ContactSet.Where(x => x.Tenant == t), (db, x) => db.ContactSet.Delete(x)),
        S("establishments", (db, t) => db.EstablishmentSet.Where(x => x.Tenant == t), (db, x) => db.EstablishmentSet.Delete(x)),
        S("companies", (db, t) => db.CompanySet.Where(x => x.Tenant == t), (db, x) => db.CompanySet.Delete(x)),
        S("config proposals", (db, t) => db.ConfigProposalSet.Where(x => x.Product.Tenant == t), (db, x) => db.ConfigProposalSet.Delete(x)),
        S("configuration versions", (db, t) => db.ConfigurationVersionSet.Where(x => x.Product.Tenant == t), (db, x) => db.ConfigurationVersionSet.Delete(x)),
        S("product chats", (db, t) => db.ProductChatSet.Where(x => x.Tenant == t), (db, x) => db.ProductChatSet.Delete(x)),
        S("process analyses", (db, t) => db.ProcessAnalysisSet.Where(x => x.Product.Tenant == t), (db, x) => db.ProcessAnalysisSet.Delete(x)),
        S("document rules", (db, t) => db.DocumentRuleSet.Where(x => x.DocumentTemplate.Tenant == t), (db, x) => db.DocumentRuleSet.Delete(x)),
        S("step rules", (db, t) => db.ActivityRulesSet.Where(x => x.DefaultActivity.Tenant == t), (db, x) => db.ActivityRulesSet.Delete(x)),
        S("deal settings", (db, t) => db.DealSettingSet.Where(x => x.Tenant == t), (db, x) => db.DealSettingSet.Delete(x)),
        S("stage criteria", (db, t) => db.StageCriterionSet.Where(x => x.Tenant == t), (db, x) => db.StageCriterionSet.Delete(x)),
        S("inquiry sources", (db, t) => db.InquirySourceSet.Where(x => x.Tenant == t), (db, x) => db.InquirySourceSet.Delete(x)),
        S("steps", (db, t) => db.DefaultActivitySet.Where(x => x.Tenant == t), (db, x) => db.DefaultActivitySet.Delete(x)),
        S("document templates", (db, t) => db.DocumentTemplateSet.Where(x => x.Tenant == t), (db, x) => db.DocumentTemplateSet.Delete(x)),
        S("prompts", (db, t) => db.PromptSettingSet.Where(x => x.Tenant == t), (db, x) => db.PromptSettingSet.Delete(x)),
        S("price items", (db, t) => db.PriceItemSet.Where(x => x.PriceTier.Product.Tenant == t), (db, x) => db.PriceItemSet.Delete(x)),
        S("price tiers", (db, t) => db.PriceTierSet.Where(x => x.Product.Tenant == t), (db, x) => db.PriceTierSet.Delete(x)),
        S("sales targets", (db, t) => db.SalesTargetSet.Where(x => x.Tenant == t), (db, x) => db.SalesTargetSet.Delete(x)),
        S("tags", (db, t) => db.TagSet.Where(x => x.Tenant == t), (db, x) => db.TagSet.Delete(x)),
        S("mailboxes", (db, t) => db.MailboxSet.Where(x => x.Tenant == t), (db, x) => db.MailboxSet.Delete(x)),
        S("sub-products", (db, t) => db.ProductSet.Where(x => x.Tenant == t && x.ParentProduct != null), (db, x) => db.ProductSet.Delete(x)),
        S("products", (db, t) => db.ProductSet.Where(x => x.Tenant == t), (db, x) => db.ProductSet.Delete(x)),
        S("ERP targets", (db, t) => db.ErpTargetSet.Where(x => x.Tenant == t), (db, x) => db.ErpTargetSet.Delete(x)),
        S("integrations", (db, t) => db.TenantModuleSet.Where(x => x.Tenant == t), (db, x) => db.TenantModuleSet.Delete(x)),
        S("API tokens", (db, t) => db.ApiTokenSet.Where(x => x.Tenant == t), (db, x) => db.ApiTokenSet.Delete(x)),
        S("number series", (db, t) => db.NumberSeriesSet.Where(x => x.Tenant == t), (db, x) => db.NumberSeriesSet.Delete(x)),
        S("invites", (db, t) => db.TenantInviteSet.Where(x => x.Tenant == t), (db, x) => db.TenantInviteSet.Delete(x)),
        S("usage", (db, t) => db.TenantUsageSet.Where(x => x.Tenant == t), (db, x) => db.TenantUsageSet.Delete(x)),
        S("roles", (db, t) => db.RoleSet.Where(x => x.Tenant == t), (db, x) => db.RoleSet.Delete(x)),
        S("memberships", (db, t) => db.TenantMembershipSet.Where(x => x.Tenant == t), (db, x) => db.TenantMembershipSet.Delete(x)),
    };

    public static string DryRun(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        Operator.Require(db, ctx);
        if (tenant == null) throw new BusinessException(App.Translations.Tenancy.ChooseTenant2);
        var counts = Steps.Select(s => (s.Name, Count: s.Count(db, tenant))).Where(c => c.Count > 0).ToList();
        return counts.Count == 0
            ? Texts.Format(App.Translations.Tenancy.HoldsData, tenant.Code)
            : Texts.Format(App.Translations.Tenancy.PurgeWouldDelete, tenant.Code, string.Join(", ", counts.Select(c => $"{c.Count} {c.Name}")));
    }

    public static string Run(AppDatabase db, IBusinessContext ctx, Tenant tenant, string typedCode)
    {
        Operator.Require(db, ctx);
        if (tenant == null) throw new BusinessException(App.Translations.Tenancy.ChooseTenant2);
        if (tenant.Active) throw new BusinessException(Texts.Format(App.Translations.Tenancy.DeactivateFirstTokensWebhooksMembers, tenant.Code));
        if (!string.Equals((typedCode ?? "").Trim(), tenant.Code, StringComparison.Ordinal))
            throw new BusinessException(Texts.Format(App.Translations.Tenancy.TypeTenantSCodeConfirm, tenant.Code));
        if (Operator.TenantOf(db)?.Id == tenant.Id) throw new BusinessException(App.Translations.Tenancy.OperatorTenantNeverPurged);
        var done = new List<string>();
        var failed = new List<string>();
        foreach (var step in Steps)
        {
            try
            {
                var n = step.Delete(db, tenant);
                if (n > 0) done.Add($"{n} {step.Name}");
            }
            catch (Exception ex)
            {
                failed.Add($"{step.Name}: {ex.Message}");
                App.Log.Error($"TenantPurge {tenant.Code}: {step.Name} failed", ex);
            }
        }

        var subscription = db.TenantSubscriptionSet.FirstOrDefault(s => s.Tenant == tenant)
            ?? db.TenantSubscriptionSet.Add(new TenantSubscription { Tenant = tenant, Plan = "", Status = "", Note = "" });
        subscription.Status = "PURGED";
        subscription.Note = $"purged {DateTime.Now:yyyy-MM-dd HH:mm} by {ctx?.User?.Name}: {string.Join(", ", done)}";
        db.SaveChanges();
        App.Log.Warning($"TenantPurge: {tenant.Code} purged by {ctx?.User?.Name} - {string.Join(", ", done)}{(failed.Count > 0 ? "; FAILED: " + string.Join("; ", failed) : "")}");
        return $"{tenant.Code} purged: {(done.Count == 0 ? "nothing" : string.Join(", ", done))}." + (failed.Count == 0 ? "" : " Not deleted (see the log): " + string.Join("; ", failed));
    }
}
