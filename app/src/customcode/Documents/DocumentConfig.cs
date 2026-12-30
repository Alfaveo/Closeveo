namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DocumentConfig
{
    public sealed class Report
    {
        public int Templates, Rules, Copies, Followers, Archived;
        public List<string> Notes = new List<string>();
        public bool IsEmpty => Templates == 0 && Rules == 0 && Copies == 0 && Followers == 0 && Archived == 0;
        public override string ToString() =>
            $"{Templates} template(s) took the settings of their step, {Rules} rule(s) moved, {Copies} shared template(s) copied, "
            + $"{Followers} rule(s) create the document instead of its step, {Archived} document step(s) archived"
            + (Notes.Count == 0 ? "" : ": " + string.Join("; ", Notes));
    }

    internal static List<DefaultActivity> StepsOf(AppDatabase db, DocumentTemplate template) =>
        template == null
            ? new List<DefaultActivity>()
            : db.DefaultActivitySet.Where(a => a.DocumentTemplate == template && a.StepOperation == StepOperation.DOCUMENT_FILL)
                .ToList().OrderBy(a => a.Archived).ThenBy(a => a.Name).ToList();

    private static bool HasSettings(DefaultActivity step) =>
        step.OutputPrompt != null || step.InputPrompt != null || step.DefaultAssignmentTo != null || HasInput(step);

    private static bool HasInput(DefaultActivity step) => step.StepInputSource != null && step.StepInputSource != StepInputSource.NONE;

    private static bool Same(DefaultActivity step, DocumentTemplate t) =>
        step.OutputPrompt?.Id == t.FillPrompt?.Id && step.InputPrompt?.Id == t.BriefPrompt?.Id
        && (step.StepInputSource ?? StepInputSource.NONE) == (t.FillInput ?? StepInputSource.NONE);

    internal static DocumentStatus StatusOf(ActivityState outcome) =>
        outcome == ActivityState.WON ? DocumentStatus.SIGNED
        : outcome == ActivityState.NEXT || outcome == ActivityState.CLOSE ? DocumentStatus.CONFIRMED
        : null;

    public static void ConvertAfterStart(AppDatabase db)
    {
        if (converted)
            return;
        lock (ConvertLock)
        {
            if (converted)
                return;
            try { Convert(db); }
            catch (Exception ex) { App.Log.Error("DocumentConfig: the settings of the document steps could not be moved to their templates", ex); }
            try { CloseOpenDocumentSteps(db); }
            catch (Exception ex) { App.Log.Error("DocumentConfig: the open document steps could not be closed", ex); }
            converted = true;
        }
    }

    private static volatile bool converted;
    private static readonly object ConvertLock = new object();

    internal static void AfterImport(AppDatabase db, SettingsExportDto file, Dictionary<string, DocumentTemplate> templateByKey)
    {
        var pinned = file.DefaultActivities.Where(a => a.StepOperation == StepOperation.DOCUMENT_FILL.Code && a.DocumentTemplateKey != null)
            .Select(a => a.DocumentTemplateKey).ToHashSet();
        foreach (var dto in file.DocumentTemplates.Where(t => t.DocumentRules == null && t.Key != null && pinned.Contains(t.Key)))
        {
            if (!templateByKey.TryGetValue(dto.Key, out var template))
                continue;
            template.FillPrompt = null;
            template.BriefPrompt = null;
            template.FillInput = StepInputSource.NONE;
            template.DefaultOwner = null;
            ClearRules(db, template);
        }
        db.SaveChangesWithoutEventPropagation();
        Convert(db, TenantRun.Ambient(db), allRules: true);
    }

    internal static void ClearRules(AppDatabase db, DocumentTemplate template)
    {
        foreach (var rule in db.DocumentRuleSet.Where(r => r.DocumentTemplate == template).ToList())
        {
            rule.NextActivities?.Clear();
            rule.NextTemplates?.Clear();
            db.DocumentRuleSet.Delete(rule);
        }
        db.SaveChangesWithoutEventPropagation();
    }

    public static Report Convert(AppDatabase db, Tenant tenant = null, bool allRules = false)
    {
        var report = new Report();
        var steps = db.DefaultActivitySet.Where(a => a.StepOperation == StepOperation.DOCUMENT_FILL && a.DocumentTemplate != null)
            .ToList().Where(a => tenant == null || a.Tenant?.Id == tenant.Id).OrderBy(a => a.Archived).ThenBy(a => a.Name).ToList();

        var owners = new Dictionary<Guid, DefaultActivity>();
        foreach (var step in steps)
        {
            var template = step.DocumentTemplate;
            var rules = (step.ActivityRules ?? Enumerable.Empty<ActivityRules>()).ToList();
            var movable = rules.Where(Matters).ToList();

            var ownCopy = false;
            if (!step.Archived && HasSettings(step) && !Same(step, template) && owners.TryGetValue(template.Id, out var first))
            {
                template = Copy(db, template, step);
                step.DocumentTemplate = template;
                ownCopy = true;
                report.Copies++;
                report.Notes.Add($"'{step.Name}' shared its template with '{first.Name}' and has other settings, it has its own copy now");
            }

            if (HasSettings(step))
            {

                if (!step.Archived || !DocumentFill.HasOwnSettings(template))
                {
                    if (step.OutputPrompt != null || step.InputPrompt != null || HasInput(step))
                    {
                        template.FillPrompt = step.OutputPrompt;
                        template.BriefPrompt = step.InputPrompt;
                        template.FillInput = step.StepInputSource ?? StepInputSource.NONE;
                    }
                    if (step.DefaultAssignmentTo != null)
                        template.DefaultOwner = step.DefaultAssignmentTo;
                    report.Templates++;
                }
                step.OutputPrompt = null;
                step.InputPrompt = null;
                step.StepInputSource = StepInputSource.NONE;
                step.DefaultAssignmentTo = null;
            }

            if (!step.Archived && step.Product != null && template.Product?.Id != step.Product.Id)
            {
                var templateId = template.Id;
                var alone = steps.Count(s => !s.Archived && s.DocumentTemplate?.Id == templateId) == 1;
                if (ownCopy || (template.Product == null && alone && step.Product.ParentProduct != null))
                {
                    template.Product = step.Product;
                    report.Notes.Add($"template '{template.Name}' took the product '{step.Product.Name}' of its step '{step.Name}'");
                }
                else if (template.Product != null || step.Product.ParentProduct != null)
                {
                    var original = template;
                    template = CopyForProduct(db, original, step);
                    step.DocumentTemplate = template;
                    report.Copies++;
                    report.Notes.Add($"step '{step.Name}' is of product '{step.Product.Name}', its template '{original.Name}' of "
                        + $"'{original.Product?.Name ?? "no product"}': the step has the template '{template.Name}' of its product now");
                }
            }
            if (!owners.ContainsKey(template.Id))
                owners[template.Id] = step;
            db.SaveChangesWithoutEventPropagation();

            foreach (var rule in movable)
            {

                if (!step.Archived && Move(db, template, rule))
                    report.Rules++;
            }

            foreach (var rule in rules)
            {
                rule.NextActivities?.Clear();
                db.ActivityRulesSet.Delete(rule);
            }
            if (rules.Count > 0)
                db.SaveChangesWithoutEventPropagation();
        }

        var live = steps.Where(s => !s.Archived).ToList();
        if (live.Count > 0 || allRules)
        {
            MoveFollowers(db, tenant, report);

            var entries = new HashSet<Guid>(
                db.DealSettingSet.ToList().Where(d => (tenant == null || d.Tenant?.Id == tenant.Id) && d.DefaultActivity != null).Select(d => d.DefaultActivity.Id)
                .Concat(db.InquirySourceSet.ToList().Where(l => tenant == null || l.Tenant?.Id == tenant.Id)
                    .SelectMany(l => l.DefaultActivities ?? Enumerable.Empty<DefaultActivity>()).Where(a => a != null).Select(a => a.Id)));
            foreach (var step in live)
            {
                if (step.ImplicitStep || entries.Contains(step.Id))
                {
                    report.Notes.Add($"document step '{step.Name}' stays a step: it is "
                        + (step.ImplicitStep ? "implicit" : "the first step of an inquiry source or a deal setting") + ", no rule creates it");
                    continue;
                }
                step.Archived = true;
                report.Archived++;
            }
            db.SaveChangesWithoutEventPropagation();
        }

        if (!report.IsEmpty)
            App.Log.Info("DocumentConfig: " + report);
        return report;
    }

    private static void MoveFollowers(AppDatabase db, Tenant tenant, Report report)
    {
        foreach (var rule in db.ActivityRulesSet.ToList()
            .Where(r => r.DefaultActivity != null && (tenant == null || r.DefaultActivity.Tenant?.Id == tenant.Id)).ToList())
        {
            if (MoveFollowers(rule.NextActivities, rule.NextTemplates, $"rule '{rule.DefaultActivity.Name}' [{rule.ActivityState?.Code ?? "-"}]", report))
                report.Followers++;
        }
        foreach (var rule in db.DocumentRuleSet.ToList()
            .Where(r => r.DocumentTemplate != null && (tenant == null || r.DocumentTemplate.Tenant?.Id == tenant.Id)).ToList())
        {
            if (MoveFollowers(rule.NextActivities, rule.NextTemplates, $"rule of document '{rule.DocumentTemplate.Name}' [{rule.DocumentStatus?.Code ?? "-"}]", report))
                report.Followers++;
        }
        db.SaveChangesWithoutEventPropagation();
    }

    private static bool MoveFollowers(ICollection<DefaultActivity> nextActivities, ICollection<DocumentTemplate> nextTemplates,
        string where, Report report)
    {
        var steps = (nextActivities ?? new List<DefaultActivity>())
            .Where(n => n != null && StepRunner.IsDocumentStep(n) && n.DocumentTemplate != null).ToList();
        foreach (var step in steps)
        {
            var template = step.DocumentTemplate;
            if (step.Archived || template.Archived)
                report.Notes.Add($"{where} listed the archived document step '{step.Name}', it creates nothing");
            else if (!nextTemplates.Any(t => t.Id == template.Id))
                nextTemplates.Add(template);
            nextActivities.Remove(step);
        }
        return steps.Count > 0;
    }

    internal static int CloseOpenDocumentSteps(AppDatabase db)
    {
        var open = db.ActivitySet
            .Where(a => a.Type == ActivityType.Document
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI || a.ActivityState == ActivityState.STAY))
            .ToList()
            .Where(a => StepRunner.IsDocumentStep(a.DefaultActivity) || a.GeneratedDocument != null).ToList();
        if (open.Count == 0)
            return 0;

        var recent = DateTime.Now.AddDays(-1);
        var closed = 0;
        foreach (var step in open)
        {

            try
            {
                using (TenantRun.Enter(step.Deal?.Tenant ?? step.Tenant))
                {
                    if (CloseOpenDocumentStep(db, step, recent))
                        closed++;
                }
            }
            catch (Exception ex)
            {
                App.Log.Error($"DocumentConfig: the open document step '{step.Name}' (id={step.Id}) could not be closed", ex);
            }
        }

        App.Log.Info($"DocumentConfig: {closed} open document step(s) closed, documents are made without an activity now.");
        return closed;
    }

    private static bool CloseOpenDocumentStep(AppDatabase db, Activity step, DateTime recent)
    {
        var document = step.GeneratedDocument ?? StepRunner.FindExistingDocument(db, step);
        var template = step.DefaultActivity?.DocumentTemplate;
        if (document == null && template != null && !template.Archived && step.DateCreated >= recent
            && step.Deal != null)
        {

            document = DocumentFill.Create(db, new DocumentFill.Request
            {
                Template = template,
                Deal = step.Deal,
                Contact = step.Contact,
                SourceActivity = step.PreviousActivity,
                Step = step,
            });
            step.GeneratedDocument = document;
            step.ActivitySummary = document.DocumentNumber ?? "";
            App.Log.Info($"DocumentConfig: the open document step '{step.Name}' got its document directly.");
        }
        else if (document == null)
            App.Log.Warning($"DocumentConfig: the document step '{step.Name}' (id={step.Id}) from {step.DateCreated:d} never made "
                + "its document and is closed. Create the document on the deal by hand if it is still wanted.");

        step.WaitingForPreviousActivity = false;
        if (step.ActivityState == ActivityState.AI)
            AiOwnership.Release(db, step, "document steps no longer run as activities", save: false);
        var closes = step.CanChangeState(ActivityState.CLOSE);
        if (closes)
            step.ActivityState = ActivityState.CLOSE;
        else
            App.Log.Warning($"DocumentConfig: the document step '{step.Name}' (id={step.Id}) cannot be closed from "
                + $"{step.ActivityState?.Code ?? "-"}, it stays open.");
        db.SaveChangesWithoutEventPropagation();
        return closes;
    }

    private static bool Matters(ActivityRules rule) =>
        StatusOf(rule.ActivityState) != null
        && (rule.MoveToNextStage != DealStage._0NONE || (rule.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Any());

    private static bool Move(AppDatabase db, DocumentTemplate template, ActivityRules rule)
    {
        var status = StatusOf(rule.ActivityState);
        var target = db.DocumentRuleSet.Where(r => r.DocumentTemplate == template && r.DocumentStatus == status).ToList().FirstOrDefault();
        var changed = false;
        if (target == null)
        {
            target = db.DocumentRuleSet.Add(new DocumentRule { DocumentTemplate = template, DocumentStatus = status, MoveToNextStage = DealStage._0NONE });
            db.SaveChangesWithoutEventPropagation();
            changed = true;
        }
        if (target.MoveToNextStage == DealStage._0NONE && rule.MoveToNextStage != DealStage._0NONE)
        {
            target.MoveToNextStage = rule.MoveToNextStage;
            changed = true;
        }
        foreach (var next in (rule.NextActivities ?? Enumerable.Empty<DefaultActivity>()).ToList())
        {
            if (StepRunner.IsDocumentStep(next) && next.DocumentTemplate != null)
            {
                if (target.NextTemplates.Any(t => t.Id == next.DocumentTemplate.Id)) continue;
                target.NextTemplates.Add(next.DocumentTemplate);
            }
            else
            {
                if (target.NextActivities.Any(a => a.Id == next.Id)) continue;
                target.NextActivities.Add(next);
            }
            changed = true;
        }
        db.SaveChangesWithoutEventPropagation();
        return changed;
    }

    private static DocumentTemplate CopyForProduct(AppDatabase db, DocumentTemplate t, DefaultActivity step)
    {
        var name = $"{t.Name} ({step.Product.Name})";
        var tenantId = t.Tenant?.Id;
        var productId = step.Product.Id;
        var existing = db.DocumentTemplateSet.Where(x => x.Name == name && !x.Archived).ToList()
            .FirstOrDefault(x => x.Tenant?.Id == tenantId && x.Product?.Id == productId);
        if (existing != null)
            return existing;

        var copy = Copy(db, t, step);
        copy.Name = name;
        copy.Product = step.Product;
        copy.FillPrompt = t.FillPrompt;
        copy.BriefPrompt = t.BriefPrompt;
        copy.FillInput = t.FillInput ?? StepInputSource.NONE;
        copy.DefaultOwner = t.DefaultOwner;
        db.SaveChangesWithoutEventPropagation();
        foreach (var rule in db.DocumentRuleSet.Where(r => r.DocumentTemplate == t).ToList())
        {
            var own = db.DocumentRuleSet.Add(new DocumentRule
            {
                DocumentTemplate = copy, DocumentStatus = rule.DocumentStatus, MoveToNextStage = rule.MoveToNextStage,
            });
            db.SaveChangesWithoutEventPropagation();
            foreach (var next in (rule.NextActivities ?? Enumerable.Empty<DefaultActivity>()).ToList())
                own.NextActivities.Add(next);
            foreach (var next in (rule.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).ToList())
                own.NextTemplates.Add(next);
        }
        db.SaveChangesWithoutEventPropagation();
        return copy;
    }

    private static DocumentTemplate Copy(AppDatabase db, DocumentTemplate t, DefaultActivity step)
    {
        var copy = db.DocumentTemplateSet.Add(new DocumentTemplate
        {
            Name = $"{t.Name} ({step.Name})", Body = t.Body, Signable = t.Signable, ProductSection = t.ProductSection, Order = t.Order, NumberPrefix = t.NumberPrefix,
            Product = t.Product, DocumentType = t.DocumentType, Tenant = t.Tenant,
        });
        db.SaveChangesWithoutEventPropagation();
        if (t.OurSignature != null && t.OurSignature.HasAnyRevision())
        {
            var signature = t.OurSignature.GetLatestRevision();
            copy.OurSignature.AddRevision(signature.FileName, signature.Content);
            db.SaveChangesWithoutEventPropagation();
        }
        return copy;
    }
}
