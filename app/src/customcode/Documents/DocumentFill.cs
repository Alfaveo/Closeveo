namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DocumentFill
{

    internal sealed class Settings
    {
        public DocumentTemplate Template;
        public PromptSetting FillPrompt;
        public PromptSetting BriefPrompt;
        public StepInputSource Input;
        public AppUser Owner;

        public bool RunsModel => FillPrompt != null || BriefPrompt != null;
    }

    internal static bool HasOwnSettings(DocumentTemplate template) =>
        template != null && (template.FillPrompt != null || template.BriefPrompt != null
            || (template.FillInput != null && template.FillInput != StepInputSource.NONE));

    internal static Settings SettingsOf(AppDatabase db, DocumentTemplate template)
    {
        if (template == null)
            return new Settings { Input = StepInputSource.NONE };

        if (!HasOwnSettings(template))
        {
            var step = DocumentConfig.StepsOf(db, template).FirstOrDefault();
            if (step != null)
                return new Settings
                {
                    Template = template,
                    FillPrompt = PromptLookup.Live(step.OutputPrompt),
                    BriefPrompt = PromptLookup.Live(step.InputPrompt),
                    Input = step.StepInputSource ?? StepInputSource.NONE,
                    Owner = template.DefaultOwner ?? step.DefaultAssignmentTo,
                };
        }

        return new Settings
        {
            Template = template,
            FillPrompt = PromptLookup.Live(template.FillPrompt),
            BriefPrompt = PromptLookup.Live(template.BriefPrompt),
            Input = template.FillInput ?? StepInputSource.NONE,
            Owner = template.DefaultOwner,
        };
    }

    public static bool RunsModel(AppDatabase db, DocumentTemplate template) => SettingsOf(db, template).RunsModel;

    public static void OnCreated(AppDatabase db, IBusinessContext ctx, GeneratedDocument document)
    {
        if (document == null || !string.IsNullOrWhiteSpace(document.DocumentNumber))
            return;

        var source = document.SourceActivity;
        if (document.Deal == null && source?.Deal != null) document.Deal = source.Deal;
        if (document.Tenant == null) document.Tenant = document.Deal?.Tenant ?? source?.Tenant;

        var deal = document.Deal;
        var template = document.DocumentTemplate;
        var settings = SettingsOf(db, template);

        if (document.Product == null) document.Product = template?.Product ?? deal?.Product ?? source?.Product;
        if (document.Contact == null) document.Contact = source?.Contact ?? deal?.Contact;
        if (document.DocumentType == null && template?.DocumentType != null) document.DocumentType = template.DocumentType;
        if (document.Owner == null)
            document.Owner = settings.Owner ?? deal?.Owner ?? UserUtils.CurrentAppUser(db, ctx?.User);

        lock (NumberLock)
        {
            document.DocumentNumber = StepRunner.NextDocumentNumber(db, template?.NumberPrefix, document.Tenant);
            db.SaveChangesWithoutEventPropagation();
        }
        if (string.IsNullOrWhiteSpace(document.Name))
            document.Name = Texts.In(document.Tenant, () => App.Translations.Documents.DocumentName, document.DocumentNumber);

        ApplyPriceTier(db, document);

        if (string.IsNullOrWhiteSpace(document.Body) && template != null)
            document.Body = FromTemplate(db, document, out _);

        ConfigStampUtils.StampDocument(document, template, settings);
        if (!settings.RunsModel && template != null)
            document.FilledAt = DateTime.Now;

        db.SaveChangesWithoutEventPropagation();

        if (settings.RunsModel)
            EngineQueue.EnqueueDocument(db, document);
        else
            AfterFill(db, document);
        App.Log.Info($"DocumentFill: document '{document.DocumentNumber}' created from '{template?.Name ?? "-"}'"
            + (settings.RunsModel ? ", the AI fills it now." : "."));
    }

    private static readonly object NumberLock = new object();

    private static void ApplyPriceTier(AppDatabase db, GeneratedDocument document)
    {
        var deal = document.Deal;
        var tier = document.PriceTier;
        if (deal == null || tier == null || deal.PriceTier?.Id == tier.Id)
            return;
        try
        {
            DealUtils.ApplyPriceTier(db, deal, tier);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DocumentFill: price tier '{tier.Name}' could not be applied to deal '{deal.Name}' ({ex.Message}).");
            document.ErrorMessage = Texts.In(document.Tenant, () => App.Translations.Products.TierApplyFailed, tier.Name, ex.Message);
        }
    }

    public sealed class Request
    {
        public DocumentTemplate Template;
        public Deal Deal;
        public Contact Contact;
        public Product Product;
        public PriceTier PriceTier;
        public AppUser Owner;
        public string Brief;
        public Activity SourceActivity;
        public GeneratedDocument SourceDocument;

        public Activity Step;
    }

    internal static GeneratedDocument Create(AppDatabase db, Request request)
    {
        var document = db.GeneratedDocumentSet.Add(new GeneratedDocument
        {
            DocumentTemplate = request.Template,
            Deal = request.Deal,
            Contact = request.Contact,
            Product = request.Product,
            PriceTier = request.PriceTier,
            Owner = request.Owner,
            Brief = request.Brief ?? "",
            SourceActivity = request.SourceActivity,
            SourceDocument = request.SourceDocument,
            Activity = request.Step,
            Tenant = request.Deal?.Tenant ?? request.SourceActivity?.Tenant ?? request.Step?.Tenant
                ?? request.SourceDocument?.Tenant,
        });
        db.SaveChanges();

        var id = document.Id;
        return db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == id) ?? document;
    }

    internal static StepRunner.StepResult RunStep(AppDatabase db, Activity step, DefaultActivity da, bool force)
    {

        DocumentConfig.ConvertAfterStart(db);
        var document = StepRunner.FindExistingDocument(db, step);
        if (document == null)
        {
            document = Create(db, new Request
            {
                Template = da.DocumentTemplate,
                Deal = step.Deal,
                Contact = step.Contact,
                Product = da.Product ?? step.Deal?.Product ?? step.Product,

                Owner = da.DefaultAssignmentTo,
                Brief = StepRunner.BriefOf(step, da),
                SourceActivity = step.PreviousActivity,
                Step = step,
            });
        }
        else if (force)
        {
            var refusal = Regenerate(db, document, null);
            if (refusal != null)
                return StepRunner.StepResult.Skipped(refusal);
        }

        step.GeneratedDocument = document;
        step.WaitingForPreviousActivity = false;
        step.ErrorMessage = "";

        step.ActivitySummary = document.DocumentNumber ?? "";
        AiOwnership.Release(db, step, "the document was created", save: false);
        if (step.ActivityState != ActivityState.CLOSE && step.CanChangeState(ActivityState.CLOSE))
            step.ActivityState = ActivityState.CLOSE;
        db.SaveChanges();
        return StepRunner.StepResult.Completed(document.DocumentNumber);
    }

    internal enum Result { Done, Waiting, Skipped, Failed }

    private static readonly Dictionary<Guid, object> Gates = new Dictionary<Guid, object>();

    internal static object GateOf(Guid documentId)
    {
        lock (Gates)
        {
            if (!Gates.TryGetValue(documentId, out var gate))
                Gates[documentId] = gate = new object();
            return gate;
        }
    }

    internal static Result Run(AppDatabase db, GeneratedDocument given, out string message)
    {
        var id = given.Id;
        lock (GateOf(id))
        {

            var document = db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == id);
            message = WhyNotRun(document);
            if (message != null)
                return Result.Skipped;

            var settings = SettingsOf(db, document.DocumentTemplate);
            try
            {
                var input = InputOf(db, document, settings, probe: false, out var waiting);
                if (waiting != null)
                {
                    document.WaitingForInput = true;
                    document.ErrorMessage = "";
                    db.SaveChangesWithoutEventPropagation();
                    message = waiting;
                    return Result.Waiting;
                }

                var body = Write(db, document, settings, input, out var notice);
                return Store(db, document, body, notice, out message);
            }
            catch (Exception ex)
            {
                App.Log.Error($"DocumentFill: document '{document.DocumentNumber}' could not be filled", ex);
                message = ex.Message;
                var error = ActivityRecovery.AiFailureMessage(ex, Texts.Format(App.Translations.Documents.FillFailed, ex.Message));
                Save(db, document, d =>
                {
                    d.WaitingForInput = false;
                    d.AiStop = DateTime.Now;
                    d.ErrorMessage = error;
                    return true;
                });
                return Result.Failed;
            }
        }
    }

    internal static string WhyNotRun(GeneratedDocument document)
    {
        if (document == null) return "the document no longer exists";
        if (document.DocumentStatus == DocumentStatus.CANCELED) return "the document was cancelled";
        if (DocumentFlow.IsLocked(document)) return "the document is already confirmed";
        if (document.FilledAt.HasValue) return "the document already has its content";
        if (document.DocumentTemplate == null) return "the document has no template";
        return null;
    }

    internal static string LiveWaitReason(AppDatabase db, GeneratedDocument document)
    {
        InputOf(db, document, SettingsOf(db, document.DocumentTemplate), probe: true, out var waiting);
        return waiting;
    }

    private static string InputOf(AppDatabase db, GeneratedDocument document, Settings settings, bool probe, out string waiting)
    {
        waiting = null;
        var brief = StepRunner.BriefFingerprintBasis(document.Brief).Length == 0 ? null : document.Brief;

        if (settings.BriefPrompt != null && brief != null && BriefWritten(document))
            return brief;

        if (document.SourceInBrief && brief != null)
            return brief;

        string material = null;
        var fromSource = false;
        var source = document.SourceActivity;
        if (settings.Input == StepInputSource.PREVIOUS_OUTPUT && source != null)
        {
            fromSource = true;
            if (ActivityUtils.IsCancelled(source))
                waiting = Texts.Format(App.Translations.Steps.PreviousCancelled, source.Name);
            else
            {
                material = StepRunner.ReadPreviousOutput(db, source);
                if (string.IsNullOrWhiteSpace(material))
                    waiting = Texts.Format(App.Translations.Steps.PreviousNoOutput, source.Name);
            }
            if (waiting != null)
                return null;
        }
        else if (settings.Input == StepInputSource.ATTACHMENTS)
        {

            var files = source != null ? db.AttachmentSet.Where(a => a.Activity == source).ToList() : new List<Attachment>();
            if (files.Count == 0 && document.Deal != null)
                files = db.AttachmentSet.Where(a => a.Deal == document.Deal).ToList();
            if (files.Count > 0)
                material = probe ? "-" : StepRunner.AttachmentsText(db, files, document.Product);
        }
        else if (settings.Input != null && settings.Input != StepInputSource.NONE && document.Deal != null)
        {

            material = probe ? "-" : DealUtils.BuildDealEvidence(db, document.Deal, out _);
        }

        var input = brief == null
            ? material
            : (string.IsNullOrWhiteSpace(material) ? "" : material + "\n\n") + "The sales rep's instructions for this document:\n" + brief;

        if (!probe && fromSource && settings.BriefPrompt == null && !string.IsNullOrWhiteSpace(material))
            KeepSourceInBrief(db, document, source, material, brief);
        return input;
    }

    private static void KeepSourceInBrief(AppDatabase db, GeneratedDocument document, Activity source, string material, string note)
    {
        var heading = Texts.In(document.Tenant, () => App.Translations.Documents.BriefFromActivity, source.Name);
        var noteHeading = Texts.In(document.Tenant, () => App.Translations.Documents.BriefInstructions);
        document.Brief = BriefWithSource(heading, HtmlUtils.EnsureHtml(material), noteHeading, note);
        document.SourceInBrief = true;
        db.SaveChangesWithoutEventPropagation();
    }

    internal static string BriefWithSource(string heading, string materialHtml, string noteHeading, string note)
    {
        string Heading(string text) => $"<p><strong>{System.Net.WebUtility.HtmlEncode(text ?? "")}</strong></p>";
        return Heading(heading) + (materialHtml ?? "") + (string.IsNullOrWhiteSpace(note) ? "" : Heading(noteHeading) + note);
    }

    internal static bool BriefWritten(GeneratedDocument document) =>
        document.FilledAt.HasValue || !string.IsNullOrWhiteSpace(document.FillFingerprint);

    private static string FromTemplate(AppDatabase db, GeneratedDocument document, out bool noPrice)
    {
        var body = DocumentFlow.FillDocumentPlaceholders(DocumentSections.TemplateBody(db, document), document.Deal,
            DocumentFlow.ContactOf(document), document.DocumentNumber);
        var lines = DocumentPrices.Lines(db, document.Deal);
        body = PriceSlots.Fill(body, lines, PriceRenderOptions.ForCurrency(ProductSettings.CurrencyCode(document.Product)), out var slots);
        noPrice = !slots.NoSlot && PriceSlots.ForDocument(lines).All(l => l.Optional);
        return body;
    }

    private static string Write(AppDatabase db, GeneratedDocument document, Settings settings, string input, out string notice)
    {
        if (string.IsNullOrWhiteSpace(settings.Template.Body))
            throw new BusinessException(Texts.Format(App.Translations.Documents.TemplateHasNoBody, settings.Template.Name));

        var body = FromTemplate(db, document, out var noPrice);
        notice = noPrice ? App.Translations.Documents.ConfirmNoPrice : null;
        if (!settings.RunsModel)
            return body;
        if (input == null && settings.Input != null && settings.Input != StepInputSource.NONE)
        {
            notice = App.Translations.Documents.FilledFromTemplateOnly + (notice == null ? "" : " " + notice);
            return body;
        }

        if (settings.BriefPrompt != null && !(BriefWritten(document) && StepRunner.BriefFingerprintBasis(document.Brief).Length > 0))
        {
            var written = RunPrompt(db, document, settings.BriefPrompt, input, ActivityEvidence.EvidenceNoticeForText(db, input));
            if (string.IsNullOrWhiteSpace(written))
                throw new BusinessException(App.Translations.Engine.BriefCouldWrittenModelReturned);
            document.Brief = HtmlUtils.EnsureHtml(written);
            document.FillFingerprint = StepRunner.Fingerprint("brief", StepRunner.BriefFingerprintBasis(document.Brief));
            db.SaveChangesWithoutEventPropagation();
            input = document.Brief;
        }

        if (settings.FillPrompt == null)
            return body;

        document.FillFingerprint = StepRunner.Fingerprint("fill", StepRunner.BriefFingerprintBasis(input));
        return FillWithModel(db, document, settings, body, input);
    }

    private static string FillWithModel(AppDatabase db, GeneratedDocument document, Settings settings, string template, string input)
    {
        var lines = DocumentPrices.Lines(db, document.Deal);
        var guarded = WidgetGuard.Protect(template, out var widgets);
        guarded = PriceGuard.Protect(guarded, out var prices);

        var label = settings.Input == StepInputSource.DEAL_EVIDENCE && settings.BriefPrompt == null
            ? "Deal evidence:"
            : "Technical specification (from the previous meeting):";
        var request = $"Document body template (HTML):\n{guarded}\n\n"
            + PriceGuard.Describe(prices)
            + PriceGuard.SummarizeLines(prices.IsEmpty ? null : lines)
            + DocumentSections.Describe(guarded)
            + (string.IsNullOrWhiteSpace(input) ? "" : $"{label}\n{input}");

        string Once(string extra, out string failure, out string reminder)
        {
            reminder = null;
            var raw = HtmlUtils.NormalizeAiHtml(RunPrompt(db, document, settings.FillPrompt, request + extra,
                ScriptPersonalization.PersonalizeOutputContract));

            raw = PriceGuard.Restore(raw, prices, out var restored);
            raw = WidgetGuard.Restore(raw, widgets, out _);
            if (!restored.Ok)
            {
                failure = App.Translations.Documents.AiDroppedPrices;
                reminder = PriceGuard.RetryReminder(prices);
                return null;
            }
            raw = StepRunner.ClearLeftoverMetricTokens(raw, document.DocumentNumber);
            if (DocumentFlow.IsUsableDocumentBody(raw, template, out failure, out var fault))
                return raw;
            if (fault == DocumentFlow.DocumentBodyFault.MarkersDropped)
                reminder = DocumentFlow.TemplateMarkerRetryReminder(template, DocumentFlow.CountFieldMarkers(raw));
            return null;
        }

        var filled = Once("", out var reason, out var retry);
        if (filled == null && !string.IsNullOrEmpty(retry))
        {
            App.Log.Warning($"DocumentFill: document '{document.DocumentNumber}' - {reason}; one more attempt with a reminder.");
            filled = Once("\n\n" + retry, out reason, out _);
            if (filled == null)
                throw new BusinessException(Texts.Format(App.Translations.Engine.DocumentCannotGeneratedAfterOne, reason));
        }
        if (filled == null)
            throw new BusinessException(Texts.Format(App.Translations.Engine.DocumentCannotGenerated, reason));

        return DocumentFlow.FillDocumentPlaceholders(filled, document.Deal, DocumentFlow.ContactOf(document), document.DocumentNumber);
    }

    private static string RunPrompt(AppDatabase db, GeneratedDocument document, PromptSetting prompt, string input, string contract)
    {
        var context = AiAlerts.Context;
        AiAlerts.Context = document.Name;
        document.AiStart = DateTime.Now;
        document.AiStop = null;
        document.WaitingForInput = false;
        db.SaveChangesWithoutEventPropagation();
        try
        {
            using (AiCostLedger.For(deal: document.Deal, label: prompt.Name))
                return ActivityAi.RunPrompt(db, prompt, CrmNames.ContextBlock(db, CrmNames.Of(document)) + input, contract);
        }
        finally
        {
            AiAlerts.Context = context;
            document.AiStop = DateTime.Now;
        }
    }

    private static Result Store(AppDatabase db, GeneratedDocument document, string body, string notice, out string message)
    {
        var refused = false;
        var id = document.Id;
        var fresh = db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == id) ?? document;
        var saved = Save(db, fresh, d =>
        {
            refused = DocumentFlow.IsLocked(d) || d.FilledAt.HasValue;
            if (refused)
                return false;
            d.Body = body;
            d.Brief = document.Brief ?? "";
            d.SourceInBrief = document.SourceInBrief;
            d.FillFingerprint = document.FillFingerprint ?? "";
            d.FilledAt = DateTime.Now;
            d.AiStart = document.AiStart;
            d.AiStop = document.AiStop;
            d.WaitingForInput = false;
            d.ErrorMessage = notice == null ? "" : $"{ActivityStatus.NoticeMarker} {notice}";
            return true;
        });
        if (refused)
        {
            App.Log.Warning($"DocumentFill: document '{document.DocumentNumber}' was confirmed, cancelled or edited while the AI was writing; its answer is not used.");
            message = "the document was confirmed or edited meanwhile";
            fresh.AiStop = DateTime.Now;
            db.SaveChangesWithoutEventPropagation();
            return Result.Skipped;
        }
        if (!saved)
            throw new BusinessException(App.Translations.Documents.FillNotSaved);
        message = document.DocumentNumber;
        AfterFill(db, db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == document.Id) ?? document);
        return Result.Done;
    }

    private static bool Save(AppDatabase db, GeneratedDocument document, Func<GeneratedDocument, bool> apply)
    {
        var id = document.Id;
        var target = document;
        return ConcurrentSave.Run(db,
            reload: () => { target = db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == id) ?? document; },
            apply: () => apply(target),
            what: $"fill of document {document.DocumentNumber}");
    }

    private static void AfterFill(AppDatabase db, GeneratedDocument document)
        => DocumentFlow.RePersonalizeScriptsWaitingForDocument(db, document);

    public static string Regenerate(AppDatabase db, GeneratedDocument document, string note)
    {
        if (document == null) return App.Translations.Documents.NoDocument;
        if (DocumentFlow.IsLocked(document)) return App.Translations.Documents.BodyLocked;
        if (document.DocumentTemplate == null) return App.Translations.Documents.NoTemplateToFill;

        if (StepRunner.BriefFingerprintBasis(note).Length > 0)
        {
            var extra = HtmlUtils.EnsureHtml(note);
            document.Brief = StepRunner.BriefFingerprintBasis(document.Brief).Length == 0 ? extra : document.Brief + extra;
        }
        document.FilledAt = null;
        document.ErrorMessage = "";

        db.SaveChangesWithoutEventPropagation();
        EngineQueue.EnqueueDocument(db, document);
        return null;
    }

    public static void OnBodyEdited(AppDatabase db, GeneratedDocument document)
    {
        if (document == null || document.FilledAt.HasValue || string.IsNullOrWhiteSpace(document.Body))
            return;
        document.FilledAt = DateTime.Now;
        document.WaitingForInput = false;
        if (!IsRunning(document))
            document.ErrorMessage = "";
        db.SaveChangesWithoutEventPropagation();
    }

    internal static void WakeWaiting(AppDatabase db, Activity source)
    {
        if (source == null)
            return;
        foreach (var document in db.GeneratedDocumentSet.Where(d => d.SourceActivity == source && d.WaitingForInput).ToList())
            if (WhyNotRun(document) == null)
                EngineQueue.EnqueueDocument(db, document);
    }

    internal static int AdoptForgotten(AppDatabase db)
    {
        var from = DateTime.Now.AddDays(-EngineQueue.RetryHorizonDays);
        var to = DateTime.Now.AddMinutes(-ActivityStatus.AiStaleAfterMinutes);
        var adopted = 0;
        foreach (var tenant in db.TenantSet.Where(t => t.Active).ToList())
        foreach (var document in db.GeneratedDocumentSet
                     .Where(d => d.Tenant == tenant && d.FilledAt == null && d.DocumentStatus == DocumentStatus.NEW && d.DateCreated >= from && d.DateCreated <= to)
                     .ToList())
        {
            if (WhyNotRun(document) != null || !SettingsOf(db, document.DocumentTemplate).RunsModel
                || db.EngineRunSet.Any(r => r.Document == document))
                continue;
            if (EngineQueue.EnqueueDocument(db, document) != null) adopted++;
        }
        return adopted;
    }

    public static bool IsRunning(GeneratedDocument document) =>
        document?.AiStart != null && document.AiStop == null
        && (DateTime.Now - document.AiStart.Value).TotalMinutes < ActivityStatus.AiStaleAfterMinutes;

    public static string Status(AppDatabase db, GeneratedDocument document)
    {
        if (document == null || DocumentFlow.IsLocked(document))
            return null;
        var run = EngineQueue.DescribeDocumentRun(db, document);
        if (run != null)
            return run;
        if (string.IsNullOrWhiteSpace(document.ErrorMessage))
            return null;
        return document.ErrorMessage.StartsWith(ActivityStatus.NoticeMarker, StringComparison.Ordinal)
            ? document.ErrorMessage.Substring(ActivityStatus.NoticeMarker.Length).Trim()
            : document.ErrorMessage;
    }

    public static bool HasFailed(GeneratedDocument document) =>
        document != null && !DocumentFlow.IsLocked(document) && !string.IsNullOrWhiteSpace(document.ErrorMessage)
        && !document.ErrorMessage.StartsWith(ActivityStatus.NoticeMarker, StringComparison.Ordinal);
}
