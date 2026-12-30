namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DocumentRules
{

    public static void OnStatusChanged(AppDatabase db, GeneratedDocument changed)
    {
        if (changed == null)
            return;
        DocumentConfig.ConvertAfterStart(db);
        var tenant = changed.Tenant ?? changed.Deal?.Tenant;
        using var tenantScope = tenant != null ? TenantRun.Enter(tenant) : null;
        using var language = Texts.For(tenant);

        lock (DocumentFill.GateOf(changed.Id))
        {
            var document = db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == changed.Id);
            if (document == null)
                return;
            var status = document.DocumentStatus;

            if (status == DocumentStatus.NEW)
                return;
            EngineQueue.CancelDocumentRuns(db, document, "the document is " + status.Code);
            if (status == DocumentStatus.CANCELED)
            {
                DocumentFlow.CancelEmailsWaitingForDocument(db, document);
                return;
            }

            if (status == DocumentStatus.CONFIRMED && document.PDF.HasAnyRevision() && !DocumentFlow.HasCurrentPdf(document)
                && StepRunner.TryIssueDocumentPdf(document, db: db))
                db.SaveChangesWithoutEventPropagation();

            DocumentFlow.ReleaseEmailsWaitingForDocument(db, document);

            Fire(db, document, DocumentStatus.CONFIRMED);
            if (status != DocumentStatus.CONFIRMED)
                Fire(db, document, status);
        }
    }

    internal static bool HasFired(GeneratedDocument document, DocumentStatus status) =>
        (document?.RulesFired ?? "").Split(',').Contains(status.Code);

    internal static string Mark(string fired, params DocumentStatus[] statuses)
    {
        var codes = (fired ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var status in statuses)
            if (!codes.Contains(status.Code)) codes.Add(status.Code);
        return string.Join(",", codes);
    }

    private static void Fire(AppDatabase db, GeneratedDocument document, DocumentStatus status)
    {
        if (HasFired(document, status))
            return;

        document.RulesFired = Mark(document.RulesFired, status);
        db.SaveChangesWithoutEventPropagation();

        var template = document.DocumentTemplate;
        if (template == null)
            return;
        var rules = db.DocumentRuleSet.Where(r => r.DocumentTemplate == template && r.DocumentStatus == status).ToList();

        var ofAnotherProduct = DealSteps.IsStepOfAnotherProduct(document.SourceActivity, document.Deal);
        foreach (var rule in rules)
        {

            try
            {
                if (ofAnotherProduct)
                {
                    if (document.Deal != null && rule.MoveToNextStage != null && rule.MoveToNextStage != DealStage._0NONE)
                        App.Log.Info($"DocumentRules: document '{document.DocumentNumber}' ({status.Code}) belongs to "
                            + $"'{document.SourceActivity?.Product?.Name}', another product of deal '{document.Deal.Name}': its rule's "
                            + $"stage '{rule.MoveToNextStage.Code}' does not move the deal, which stays in "
                            + $"'{document.Deal.DealStage?.Code ?? "-"}'.");
                }
                else if (document.Deal != null && rule.MoveToNextStage != DealStage._0NONE)
                {
                    ActivityOutcomes.MoveDealStage(document.Deal, rule.MoveToNextStage);
                    db.SaveChanges();
                }
            }
            catch (Exception ex)
            {
                App.Log.Error($"DocumentRules: document '{document.DocumentNumber}' ({status.Code}) could not move deal '{document.Deal?.Name}'", ex);
            }

            foreach (var next in (rule.NextActivities ?? Enumerable.Empty<DefaultActivity>()).ToList())
                Guarded(document, status, next?.Name, () => CreateActivity(db, document, next));
            foreach (var next in (rule.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).ToList())
                Guarded(document, status, next?.Name, () => CreateDocument(db, document, next));
        }
        App.Log.Info($"DocumentRules: document '{document.DocumentNumber}' {status.Code} - {rules.Count} rule(s) run.");
    }

    private static void Guarded(GeneratedDocument document, DocumentStatus status, string what, Action work)
    {
        try { work(); }
        catch (Exception ex)
        {
            App.Log.Error($"DocumentRules: '{what}' after document '{document.DocumentNumber}' ({status.Code}) could not be created", ex);
        }
    }

    internal static Product ProcessProductOf(GeneratedDocument document)
        => DealSteps.WorksFor(document?.SourceActivity) ?? document?.Deal?.Product ?? document?.Product;

    private static void CreateActivity(AppDatabase db, GeneratedDocument document, DefaultActivity next)
    {
        if (next == null || next.Archived)
            return;

        if (StepRunner.IsDocumentStep(next))
        {
            CreateDocument(db, document, next.DocumentTemplate);
            return;
        }
        if (!ProductFamilyUtils.IsAllowedNextActivity(ProcessProductOf(document), next))
            return;
        if (document.Deal == null && StepRunner.RequiresDeal(next))
            return;
        if (db.ActivitySet.Any(a => a.GeneratedDocument == document && a.DefaultActivity == next && a.ActivityState != ActivityState.CANCEL))
            return;

        if (next.Type != ActivityType.OutgoingEmail && SmartActivityEngine.HasRecentOrOpenDuplicate(db, document.Deal, next))
            return;
        if (next.Type != ActivityType.OutgoingEmail && DealSteps.DoubledFollowUp(db, document.SourceActivity, document.Deal, next) != null)
            return;

        ActivityChain.AddDocumentFollowUp(db, document, next);
        db.SaveChanges();
    }

    private static void CreateDocument(AppDatabase db, GeneratedDocument source, DocumentTemplate next)
    {
        if (next == null || next.Archived)
            return;
        if (!ProductFamilyUtils.IsAllowedProduct(ProcessProductOf(source), next.Product))
            return;
        if (db.GeneratedDocumentSet.Any(d => d.SourceDocument == source && d.DocumentTemplate == next && d.DocumentStatus != DocumentStatus.CANCELED))
            return;

        DocumentFill.Create(db, new DocumentFill.Request
        {
            Template = next,
            Deal = source.Deal,
            Contact = source.Contact,
            SourceActivity = source.SourceActivity,
            SourceDocument = source,
        });
    }
}
