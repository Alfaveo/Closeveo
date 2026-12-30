namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

public static class SettingsValidator
{
    public sealed class Report
    {
        public List<string> Errors = new List<string>();
        public List<string> Warnings = new List<string>();
        public bool Ok => Errors.Count == 0;

        public string Summarize(int max = 25)
        {
            var sb = new System.Text.StringBuilder();
            if (Errors.Count > 0)
            {
                sb.Append(Texts.Format(App.Translations.ExportImport.ValErrors, Errors.Count)).Append(" ");
                sb.Append(string.Join(" | ", Errors.Take(max)));
                if (Errors.Count > max) sb.Append(" | ").Append(Texts.Format(App.Translations.ExportImport.ValMore, Errors.Count - max));
            }
            if (Warnings.Count > 0)
            {
                if (sb.Length > 0) sb.Append(". ");
                sb.Append(Texts.Format(App.Translations.ExportImport.ValWarnings, Warnings.Count)).Append(" ");
                sb.Append(string.Join(" | ", Warnings.Take(max)));
                if (Warnings.Count > max) sb.Append(" | ").Append(Texts.Format(App.Translations.ExportImport.ValMore, Warnings.Count - max));
            }
            return sb.Length == 0 ? App.Translations.ExportImport.ValNoFindings : sb.ToString();
        }
    }

    public sealed class Options
    {

        public bool Standalone;

        public bool Demo = true;

        public HashSet<string> ExistingActivityIds;

        public HashSet<string> ExistingProducts;

        public HashSet<string> ExistingTemplateIds;
    }

    internal static bool IsExistingProduct(ProductSettingsDto p, HashSet<string> existing)
    {
        if (existing == null || existing.Count == 0)
            return false;
        if (p.Id.HasValue && existing.Contains(p.Id.Value.ToString()))
            return true;
        if (Guid.TryParse(p.Key, out var id) && existing.Contains(id.ToString()))
            return true;
        return !string.IsNullOrEmpty(p.Name) && existing.Contains(NameKey(p.Name));
    }

    internal static string NameKey(string name) => "name:" + (name ?? "");

    private static readonly HashSet<string> Advancing = new HashSet<string> { "PhoneCall", "Meeting" };

    private static readonly HashSet<string> SharedOperations = new HashSet<string> { "PROPAGATE_DEAL_DESCRIPTION" };

    private static readonly HashSet<string> RetiredOperations = new HashSet<string> { "AUDIO_TRANSCRIPT", "AI_CALL_SUMMARY" };

    private static readonly string[] KnownDocumentTypes = { "Offer", "Contract", "One-pager", "Workbook", "NDA" };

    private static readonly Dictionary<string, string[]> StepInputs = new Dictionary<string, string[]>
    {
        ["NONE"] = new[] { "NONE" },
        ["AI_WRITE"] = new[] { "NONE", "PREVIOUS_OUTPUT", "ATTACHMENTS", "DEAL_EVIDENCE" },
        ["AI_ASSESSMENT"] = new[] { "PREVIOUS_OUTPUT" },
        ["DOCUMENT_FILL"] = new[] { "NONE", "PREVIOUS_OUTPUT", "ATTACHMENTS", "DEAL_EVIDENCE" },
        ["PROPAGATE_DEAL_DESCRIPTION"] = new[] { "NONE", "PREVIOUS_OUTPUT", "DEAL_EVIDENCE" },
    };

    private static readonly string[] MergeFields = { "customer_signature_url", "product_logo_url", "offer_number", "company_footer" };
    private const string TemplateBrand = "#2563eb";

    private static string[] Codes<T>() where T : class, ICodebookEntry<T>
    {
        try { return T.AllEntries.Select(e => e.Code).ToArray(); }
        catch { return Array.Empty<string>(); }
    }

    public static Report Validate(SettingsExportDto data, Options opts = null)
    {
        opts ??= new Options();
        var r = new Report();
        void E(string m) => r.Errors.Add(m);
        void W(string m) => r.Warnings.Add(m);
        if (data == null)
        {
            E(App.Translations.ExportImport.FileEmpty);
            return r;
        }

        if (SettingsFormat.IsNewer(data))
        {
            E(Texts.Format(App.Translations.ExportImport.ImpNewerFormat, SettingsFormat.Of(data), SettingsFormat.Current));
            return r;
        }

        var aiModels = data.AiModels ?? new List<AiModelDto>();
        var promptList = data.PromptSettings ?? new List<PromptSettingDto>();
        var productList = data.Products ?? new List<ProductSettingsDto>();
        var templateList = data.DocumentTemplates ?? new List<DocumentTemplateDto>();
        var actList = data.DefaultActivities ?? new List<DefaultActivitySettingsDto>();
        var inquirySources = data.LeadSettings ?? new List<InquirySourceDto>();
        var dealSettings = data.DealSettings ?? new List<DealSettingDto>();

        var models = new HashSet<string>(aiModels.Select(a => a.Key).Where(k => k != null));
        var prompts = new HashSet<string>(promptList.Select(p => p.Key).Where(k => k != null));
        var products = new HashSet<string>(productList.Select(p => p.Key).Where(k => k != null));
        var templates = new HashSet<string>(templateList.Select(d => d.Key).Where(k => k != null));
        var acts = new HashSet<string>(actList.Select(a => a.Key).Where(k => k != null));
        foreach (var id in opts.ExistingActivityIds ?? new HashSet<string>())
            acts.Add(id);

        var ruleTemplates = new HashSet<string>(templates);
        foreach (var id in opts.ExistingTemplateIds ?? new HashSet<string>())
            ruleTemplates.Add(id);

        void Dupe(IEnumerable<string> keys, string what)
        {
            var seen = new HashSet<string>();
            foreach (var k in keys)
            {
                if (k == null) { E(Texts.Format(App.Translations.ExportImport.RecordWithoutKey, what)); continue; }
                if (!seen.Add(k)) E(Texts.Format(App.Translations.ExportImport.ValKeyTwice, what, k));
            }
        }
        Dupe(aiModels.Select(a => a.Key), "AI models");
        Dupe(promptList.Select(p => p.Key), "prompts");
        Dupe(productList.Select(p => p.Key), "products");
        Dupe(templateList.Select(d => d.Key), "document templates");
        Dupe(actList.Select(a => a.Key), "activities");

        void Ref(HashSet<string> set, string key, string where)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!set.Contains(key)) E(Texts.Format(App.Translations.ExportImport.ReferenceMissingKeyImportWould, where, key));
        }
        void Code(string[] list, string value, string where)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (!list.Contains(value)) E(Texts.Format(App.Translations.ExportImport.ValInvalidCode, where, value, string.Join(", ", list)));
        }
        var activityType = Codes<ActivityType>();
        var activityState = Codes<ActivityState>();
        var dealStage = Codes<DealStage>();
        var priceItemType = Codes<PriceItemType>();
        var currency = Codes<Currency>();
        var productPlacement = Codes<ProductPlacement>();
        var stepOperation = Codes<StepOperation>();
        var stepInputSource = Codes<StepInputSource>();
        var stepVisibility = Codes<StepVisibility>();
        var defaultPromptFor = Codes<DefaultPromptFor>();
        var documentStatus = Codes<DocumentStatus>();

        foreach (var a in aiModels)
        {
            if (string.IsNullOrWhiteSpace(a.Model)) E(Texts.Format(App.Translations.ExportImport.ModelModelNameMissing, a.Key));
            else if (!Regex.IsMatch(a.Model, @"^[a-z0-9_-]+/.+", RegexOptions.IgnoreCase))
                E(Texts.Format(App.Translations.ExportImport.ValModelNotGateway, a.Key, a.Model));
            if (!string.IsNullOrEmpty(a.BackupModelKey) && !models.Contains(a.BackupModelKey))
                W(Texts.Format(App.Translations.ExportImport.ModelBackupModelFileMust, a.Key, a.BackupModelKey));
        }

        var external = new HashSet<string>();
        foreach (var p in promptList)
        {
            Ref(products, p.ProductKey, $"prompt {p.Key}.productKey");
            Code(defaultPromptFor, p.DefaultPromptFor, $"prompt {p.Key}.defaultPromptFor");
            if (string.IsNullOrWhiteSpace(p.Prompt)) E(Texts.Format(App.Translations.ExportImport.PromptEmptyText, p.Key));
            if (string.IsNullOrEmpty(p.AiModelKey))
                E(Texts.Format(App.Translations.ExportImport.PromptAimodelkeyMissingProviderModel, p.Key));
            else if (!models.Contains(p.AiModelKey))
                external.Add(p.AiModelKey);
            if (p.Prompt != null && p.Prompt.Contains('—')) W(Texts.Format(App.Translations.ExportImport.PromptContainsEmDashHouse, p.Key));
        }
        if (external.Count > 0)
            E(Texts.Format(App.Translations.ExportImport.ValPromptsExternalModels, external.Count, string.Join(", ", external)));

        foreach (var p in productList)
        {
            Code(currency, p.Currency, $"product {p.Key}.currency");
            Code(productPlacement, p.OtherProcessProduct, $"product {p.Key}.otherProcessProduct");
            Ref(prompts, p.DealSummaryPromptKey, $"product {p.Key}.dealSummaryPromptKey");
            Ref(products, p.ParentProductKey, $"product {p.Key}.parentProductKey");
            if (p.ParentProductKey != null && p.ParentProductKey == p.Key) E(Texts.Format(App.Translations.ExportImport.ProductOwnParent, p.Key));
            if (string.IsNullOrEmpty(p.ProductCSSFileContent))
            {

                if (IsExistingProduct(p, opts.ExistingProducts))
                    W(Texts.Format(App.Translations.ExportImport.ProductProductcssfilecontentProductExistsInstance, p.Key));
                else
                    E(Texts.Format(App.Translations.ExportImport.ProductEmptyProductcssfilecontentStylesheetInherited, p.Key));
            }
            var tiers = p.PriceTiers ?? new List<PriceTierDto>();
            var ownTemplates = templateList.Where(d => d.ProductKey == p.Key).ToList();
            if (tiers.Count > 0 && ownTemplates.Count == 0)
                W(Texts.Format(App.Translations.ExportImport.ProductHasPriceListBut, p.Key));
            foreach (var tier in tiers)
            {
                var items = tier.PriceItems ?? new List<PriceItemDto>();
                if (items.Count == 0) W(Texts.Format(App.Translations.ExportImport.ProductPriceTierHasItem, p.Key, tier.Name));
                foreach (var i in items)
                {
                    Code(priceItemType, i.PriceItemType, $"price item {i.Key}.priceItemType");
                    if (i.PriceItemType == "BAND" && i.From == null && i.To == null) W(Texts.Format(App.Translations.ExportImport.ValBandWithoutRange, i.Key));
                    if ((i.PriceItemType == "FIXED" || i.PriceItemType == "FROM" || i.PriceItemType == "UNIT") && i.Price == 0) W(Texts.Format(App.Translations.ExportImport.PriceItemTypeZeroPrice, i.Key, i.PriceItemType));
                    if (string.IsNullOrEmpty(i.Description)) W(Texts.Format(App.Translations.ExportImport.PriceItemDescriptionCardOffer, i.Key));
                }
            }
            if (string.IsNullOrEmpty(p.DealSummaryPromptKey)) W(Texts.Format(App.Translations.ExportImport.ProductDealsummarypromptkeyDealDescriptionComes, p.Key));
        }

        var targeted = new HashSet<string>();

        foreach (var d in templateList)
        {
            Ref(products, d.ProductKey, $"template {d.Key}.productKey");
            var body = d.Body ?? "";
            if (string.IsNullOrWhiteSpace(body)) E(Texts.Format(App.Translations.ExportImport.TemplateEmptyBody, d.Key));
            if (!KnownDocumentTypes.Contains(d.DocumentType ?? ""))
                W(Texts.Format(App.Translations.ExportImport.ValUnknownDocumentType, d.Key, d.DocumentType, string.Join(", ", KnownDocumentTypes)));

            if (d.ProductSection == true)
            {
                if (string.IsNullOrEmpty(d.ProductKey)) W(Texts.Format(App.Translations.ExportImport.TemplateSectionWithoutProduct, d.Key));
            }
            else if (d.DocumentType == "Offer" || d.DocumentType == "Contract")
            {
                if (!body.Contains(PriceSlots.Attribute))
                    E(Texts.Format(App.Translations.ExportImport.TemplateMissingPricesRenderedDeal, d.Key, PriceSlots.Attribute));
                if (!body.Contains("customer_signature_url")) W(Texts.Format(App.Translations.ExportImport.TemplateCustomerSignatureBlock, d.Key));
                if (!body.Contains("product_logo_url")) W(Texts.Format(App.Translations.ExportImport.TemplateCompanyLogo, d.Key));
                if (!body.Contains("company-footer")) W(Texts.Format(App.Translations.ExportImport.TemplateFooterCompanyIdentity, d.Key));
            }
            var holes = Regex.Matches(body, @"\[[A-ZÁČĎÉĚÍŇÓŘŠŤÚŮÝŽ][^\]]{2,60}\]").Select(m => m.Value).Distinct().ToList();
            if (holes.Count > 0)
                W(Texts.Format(App.Translations.ExportImport.ValUnfilledPlaceholders, d.Key, string.Join(", ", holes.Take(4)) + (holes.Count > 4 ? " " + Texts.Format(App.Translations.ExportImport.ValAndMore, holes.Count - 4) : "")));
            var left = Regex.Matches(body, @"__[A-Z_]+__").Select(m => m.Value).Distinct().ToList();
            if (left.Count > 0) E(Texts.Format(App.Translations.ExportImport.ValTemplateMarkers, d.Key, string.Join(", ", left)));

            foreach (var rule in d.DocumentRules ?? new List<DocumentRuleDto>())
            {
                Code(documentStatus, rule.DocumentStatus, $"template {d.Key}: documentRules.documentStatus");
                Code(dealStage, rule.MoveToNextStage, $"template {d.Key}: documentRules[{rule.DocumentStatus}].moveToNextStage");
                foreach (var k in rule.NextActivitiesKeys ?? new List<string>())
                {
                    Ref(acts, k, $"template {d.Key}: documentRules[{rule.DocumentStatus}].nextActivitiesKeys");
                    if (k != null) targeted.Add(k);
                }
                foreach (var k in rule.NextTemplatesKeys ?? new List<string>())
                    Ref(ruleTemplates, k, $"template {d.Key}: documentRules[{rule.DocumentStatus}].nextTemplatesKeys");
            }
        }

        foreach (var a in actList)
        {
            Code(activityType, a.Type, $"activity {a.Key}.type");
            Code(activityState, a.DefaultActivityState, $"activity {a.Key}.defaultActivityState");
            Code(stepOperation, a.StepOperation, $"activity {a.Key}.stepOperation");
            Code(stepInputSource, a.StepInputSource, $"activity {a.Key}.stepInputSource");
            Code(stepVisibility, a.StepVisibility, $"activity {a.Key}.stepVisibility");
            Ref(products, a.ProductKey, $"activity {a.Key}.productKey");
            Ref(prompts, a.InputPromptKey, $"activity {a.Key}.prompts.input");
            Ref(prompts, a.OutputPromptKey, $"activity {a.Key}.prompts.output");
            Ref(templates, a.DocumentTemplateKey, $"activity {a.Key}.step.documentTemplate");
            foreach (var type in a.ImplicitAfterTypes ?? new List<string>())
                Code(activityType, type, $"activity {a.Key}.step.implicitAfterTypes");

            if (!string.IsNullOrWhiteSpace(a.StepKey))
            {
                var stored = StepKeys.Normalize(a.StepKey);
                if (stored.Length == 0) E(Texts.Format(App.Translations.ExportImport.ActivityStepKeyWithoutLetter, a.Key, a.StepKey));
                else if (stored != a.StepKey) W(Texts.Format(App.Translations.ExportImport.ActivityStepKeyNotPlain, a.Key, a.StepKey, stored));
            }

            var states = new HashSet<string>();
            foreach (var rule in a.ActivityResultConfig ?? new List<ActivityResultConfigDto>())
            {
                Code(activityState, rule.ActivityState, $"activity {a.Key}: rule");
                Code(dealStage, rule.MoveToNextStage, $"activity {a.Key}: rule[{rule.ActivityState}].moveToNextStage");
                if (!states.Add(rule.ActivityState ?? "")) E(Texts.Format(App.Translations.ExportImport.ValTwoRules, a.Key, rule.ActivityState));
                if (rule.DefaultActivityKey != a.Key)
                    E(Texts.Format(App.Translations.ExportImport.ActivityRuleDefaultactivitykeyHasKey, a.Key, rule.ActivityState, rule.DefaultActivityKey));
                foreach (var k in rule.DefaultActivitiesKeys ?? new List<string>())
                {
                    Ref(acts, k, $"activity {a.Key}: rule[{rule.ActivityState}]");
                    targeted.Add(k);
                }

                foreach (var k in rule.NextTemplatesKeys ?? new List<string>())
                    Ref(ruleTemplates, k, $"activity {a.Key}: rule[{rule.ActivityState}].nextTemplatesKeys");

                if (rule.ActivityState == "NEXT" && (rule.DefaultActivitiesKeys == null || rule.DefaultActivitiesKeys.Count == 0)
                    && (rule.NextTemplatesKeys == null || rule.NextTemplatesKeys.Count == 0) && rule.MoveToNextStage != "7WON")
                    W(Texts.Format(App.Translations.ExportImport.ActivityNextLeadsNowhereRep, a.Key));
            }

            var op = a.StepOperation;
            if (!string.IsNullOrEmpty(op) && RetiredOperations.Contains(op) && a.Archived != true)
                E(Texts.Format(App.Translations.ExportImport.ActivityOperationRetiredSepCall, a.Key, op));
            else if (!string.IsNullOrEmpty(op) && op != "NONE")
            {
                var src = string.IsNullOrEmpty(a.StepInputSource) ? "NONE" : a.StepInputSource;
                if (StepInputs.TryGetValue(op, out var allowed) && !allowed.Contains(src))
                    E(Texts.Format(App.Translations.ExportImport.ValOperationInput, a.Key, op, src, string.Join(", ", allowed)));
                if (SharedOperations.Contains(op) && !opts.Standalone)
                    W(Texts.Format(App.Translations.ExportImport.ActivityOperationPostCallChain, a.Key, op));

                if (op == "DOCUMENT_FILL" && a.Archived != true)
                {
                    if (a.Type != "Document")
                        E(Texts.Format(App.Translations.ExportImport.ActivityDocumentFillMustType, a.Key, a.Type));
                    if (string.IsNullOrEmpty(a.DocumentTemplateKey))
                        E(Texts.Format(App.Translations.ExportImport.ActivityDocumentFillWithoutPinned, a.Key));
                }
                if ((op == "AI_WRITE" || op == "AI_ASSESSMENT") && string.IsNullOrEmpty(a.OutputPromptKey))
                    E(Texts.Format(App.Translations.ExportImport.ActivityOperationNeedsOutputPrompt, a.Key, op));
            }
            else if (!string.IsNullOrEmpty(a.StepInputSource) && a.StepInputSource != "NONE")
                W(Texts.Format(App.Translations.ExportImport.ActivityHasStepInputBut, a.Key, a.StepInputSource));

            if (!string.IsNullOrEmpty(a.DocumentTemplateKey) && op != "DOCUMENT_FILL")
                W(Texts.Format(App.Translations.ExportImport.ActivityPinnedTemplateWithoutOperation, a.Key));
            if (a.Type == "OutgoingEmail" && string.IsNullOrEmpty(a.EmailSubject)) W(Texts.Format(App.Translations.ExportImport.ActivityEMailWithoutSubject, a.Key));
            if (a.DefaultActivityState == "AI")
                W(Texts.Format(App.Translations.ExportImport.ActivityStateAiSetApplication, a.Key));
            if (a.DefaultActivityState == "SEND" && a.Type != "OutgoingEmail")
                W(Texts.Format(App.Translations.ExportImport.ActivityStateSendMakesSense, a.Key));
            if (Advancing.Contains(a.Type ?? "") && states.Count > 0 && !states.Contains("NORESPONSE"))
                W(Texts.Format(App.Translations.ExportImport.ActivityWithoutNoresponseRuleRep, a.Key, a.Type));
            if (Advancing.Contains(a.Type ?? "") && states.Count > 0 && !states.Contains("LOST"))
                W(Texts.Format(App.Translations.ExportImport.ActivityWithoutLostRuleLoss, a.Key, a.Type));
            if (a.Description != null && a.Description.Contains('—')) W(Texts.Format(App.Translations.ExportImport.ActivityScriptContainsEmDash, a.Key));
            var leftMarkers = Regex.Matches(a.Description ?? "", @"__[A-Z_]+__").Select(m => m.Value).Distinct().ToList();
            if (leftMarkers.Count > 0) E(Texts.Format(App.Translations.ExportImport.ValActivityMarkers, a.Key, string.Join(", ", leftMarkers)));
        }

        var entry = new HashSet<string>();
        foreach (var l in inquirySources)
        {
            Ref(products, l.ProductKey, $"leadSetting {l.Key}");
            foreach (var k in l.DefaultActivitiesKeys ?? new List<string>())
            {
                Ref(acts, k, $"leadSetting {l.Key}");
                entry.Add(k);
            }
            if (!string.IsNullOrEmpty(l.DefaultActivityKey)) { Ref(acts, l.DefaultActivityKey, $"leadSetting {l.Key}"); entry.Add(l.DefaultActivityKey); }
            if ((l.DefaultActivitiesKeys == null || l.DefaultActivitiesKeys.Count == 0) && string.IsNullOrEmpty(l.DefaultActivityKey))
                W(Texts.Format(App.Translations.ExportImport.InquirySourceWithoutActivity, l.Key));
        }
        foreach (var s in dealSettings)
        {
            Code(dealStage, s.DealStage, $"dealSetting {s.Key}.dealStage");
            Ref(acts, s.DefaultActivityKey, $"dealSetting {s.Key}");
            Ref(products, s.ProductKey, $"dealSetting {s.Key}");
            if (!string.IsNullOrEmpty(s.DefaultActivityKey)) entry.Add(s.DefaultActivityKey);
        }
        var criterionKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in data.StageCriteria ?? new List<StageCriterionDto>())
        {
            var name = c.Key ?? c.Name;
            if (string.IsNullOrWhiteSpace(c.Name)) E(Texts.Format(App.Translations.ExportImport.CriterionNameMissing, name));
            Code(dealStage, c.DealStage, $"stageCriterion {name}.dealStage");
            Ref(products, c.ProductKey, $"stageCriterion {name}");
            if (string.IsNullOrEmpty(c.ProductKey)) E(Texts.Format(App.Translations.ExportImport.CriterionProductMissing, name));
            var stage = DealStage.AllEntries.FirstOrDefault(s => s.Code == c.DealStage);
            if (stage != null ? !StageCriteria.IsOpenPipelineStage(stage) : string.IsNullOrEmpty(c.DealStage))
                E(Texts.Format(App.Translations.ExportImport.CriterionStageNotOpen, name, c.DealStage));
            var own = StageCriteria.NormalizeKey(c.CriterionKey);
            if (!string.IsNullOrWhiteSpace(c.CriterionKey) && own.Length == 0)
                E(Texts.Format(App.Translations.ExportImport.CriterionKeyWithoutLetter, name, c.CriterionKey));
            var key = own.Length > 0 ? own : StageCriteria.NormalizeKey(c.Name);
            if (key.Length > 0 && c.Archived != true && !criterionKeys.Add(c.ProductKey + "\u001f" + c.DealStage + "\u001f" + key))
                W(Texts.Format(App.Translations.ExportImport.CriterionKeyTwice, name, key));
        }
        foreach (var a in actList)
        {
            if (a.ImplicitStep == true) continue;
            if (a.Key != null && !targeted.Contains(a.Key) && !entry.Contains(a.Key) && a.Archived != true)
                W(Texts.Format(App.Translations.ExportImport.ActivityRuleEntryPointLeads, a.Key));
        }

        if (opts.Standalone)
        {
            foreach (var (role, consequence) in new[] { ("TRANSCRIPT", App.Translations.ExportImport.ValBuiltInTranscript), ("SUMMARY", App.Translations.ExportImport.ValBuiltInSummary) })
                if (!promptList.Any(p => p.DefaultPromptFor == role && string.IsNullOrEmpty(p.ProductKey)))
                    E(Texts.Format(App.Translations.ExportImport.StandaloneImportWithoutGlobalPrompt, role, consequence));
            var deal = actList.FirstOrDefault(a => a.StepOperation == "PROPAGATE_DEAL_DESCRIPTION" && a.Archived != true);
            if (deal == null)
                E(App.Translations.ExportImport.StandaloneImportWithoutStepPropagate);
            else if (deal.ImplicitStep != true || deal.StepInputSource != "PREVIOUS_OUTPUT")
                E(Texts.Format(App.Translations.ExportImport.StepDealDescriptionMustImplicit, deal.Key));
        }

        BrandCheck(productList, W);
        MergeFieldCheck(actList, promptList, templateList, W);
        if (opts.Demo) DemoCompleteness(data, W);

        return r;
    }

    private static void MergeFieldCheck(List<DefaultActivitySettingsDto> acts, List<PromptSettingDto> prompts, List<DocumentTemplateDto> templates, Action<string> W)
    {
        var promptByKey = prompts.Where(p => p.Key != null).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First());
        var templateByKey = templates.Where(t => t.Key != null).GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.First());
        foreach (var t in templates.Where(t => t.FillPromptKey != null))
        {
            if (!promptByKey.TryGetValue(t.FillPromptKey, out var fills)) continue;
            var lost = MergeFields.Where(f => (t.Body ?? "").Contains("{{" + f + "}}") && !(fills.Prompt ?? "").Contains("{{" + f + "}}")).ToList();
            if (lost.Count > 0)
                W(Texts.Format(App.Translations.ExportImport.ValVerbatimTokens, t.Key, t.Key, string.Join(", ", lost.Select(x => "{{" + x + "}}")), fills.Key));
        }
        foreach (var a in acts)
        {
            if (a.StepOperation != "DOCUMENT_FILL" || string.IsNullOrEmpty(a.DocumentTemplateKey) || string.IsNullOrEmpty(a.OutputPromptKey)) continue;
            if (!templateByKey.TryGetValue(a.DocumentTemplateKey, out var tmpl) || !promptByKey.TryGetValue(a.OutputPromptKey, out var fill)) continue;
            var used = MergeFields.Where(f => (tmpl.Body ?? "").Contains("{{" + f + "}}")).ToList();
            var missing = used.Where(f => !(fill.Prompt ?? "").Contains("{{" + f + "}}")).ToList();
            if (missing.Count > 0)
                W(Texts.Format(App.Translations.ExportImport.ValVerbatimTokens, a.Key, tmpl.Key, string.Join(", ", missing.Select(x => "{{" + x + "}}")), fill.Key));
        }
    }

    private static void BrandCheck(List<ProductSettingsDto> products, Action<string> W)
    {
        foreach (var p in products)
        {
            var css = p.ProductCSSFileContent ?? "";
            if (css.Length == 0) continue;
            var over = Regex.Match(css, @"\.[\w-]+\{--brand:[^}]*\}");
            if (!over.Success)
            {
                W(Texts.Format(App.Translations.ExportImport.ValNoBrandOverride, p.Key, TemplateBrand));
                continue;
            }
            if (over.Value.IndexOf(TemplateBrand, StringComparison.OrdinalIgnoreCase) >= 0)
                W(Texts.Format(App.Translations.ExportImport.ValDefaultBrand, p.Key, TemplateBrand));
            var set = new HashSet<string>(Regex.Matches(over.Value, @"--([\w-]+):").Select(m => m.Groups[1].Value));
            foreach (var need in new[] { "brand-dark", "brand-soft" })
                if (!set.Contains(need))
                    W(Texts.Format(App.Translations.ExportImport.ValBrandPartial, p.Key, need));
        }
    }

    private static void DemoCompleteness(SettingsExportDto data, Action<string> W)
    {
        var acts = data.DefaultActivities ?? new List<DefaultActivitySettingsDto>();
        var products = data.Products ?? new List<ProductSettingsDto>();
        bool Has(Func<DefaultActivitySettingsDto, bool> f) => acts.Any(f);

        if (!Has(a => !string.IsNullOrEmpty(a.InputPromptKey) && (string.IsNullOrEmpty(a.StepOperation) || a.StepOperation == "NONE")))
            W(App.Translations.ExportImport.DemoNoInputPrompt);
        if (!Has(a => a.StepOperation == "AI_ASSESSMENT")) W(App.Translations.ExportImport.DemoNoAssessment);

        if (!Has(a => a.StepOperation == "DOCUMENT_FILL")
            && !Has(a => (a.ActivityResultConfig ?? new List<ActivityResultConfigDto>()).Any(r => (r.NextTemplatesKeys?.Count ?? 0) > 0)))
            W(App.Translations.ExportImport.DemoNoFill);
        if (!products.Any(p => !string.IsNullOrEmpty(p.DealSummaryPromptKey))) W(App.Translations.ExportImport.DemoNoDealSummary);
        if (!(data.DocumentTemplates ?? new List<DocumentTemplateDto>()).Any(d => d.DocumentType == "Offer")) W(App.Translations.ExportImport.DemoNoOffer);
        if (!Has(a => a.Type == "OutgoingEmail")) W(App.Translations.ExportImport.DemoNoEmail);
        if (!Has(a => a.DefaultActivityState == "SEND")) W(App.Translations.ExportImport.DemoNoSend);
        if (!Has(a => Regex.IsMatch(a.Description ?? "", "contenteditable", RegexOptions.IgnoreCase)))
            W(App.Translations.ExportImport.DemoNoWidget);
        if (!Has(a => (a.ActivityResultConfig ?? new List<ActivityResultConfigDto>()).Any(r => r.MoveToNextStage == "7WON"))) W(App.Translations.ExportImport.DemoNoWin);
        if (!Has(a => (a.ActivityResultConfig ?? new List<ActivityResultConfigDto>()).Any(r => r.MoveToNextStage == "9LOST"))) W(App.Translations.ExportImport.DemoNoLoss);
        if (!products.Any(p => (p.PriceTiers ?? new List<PriceTierDto>()).Count > 0)) W(App.Translations.ExportImport.DemoNoPriceList);
        if ((data.LeadSettings ?? new List<InquirySourceDto>()).Count == 0) W(App.Translations.ExportImport.DemoNoInquirySource);
        if ((data.DealSettings ?? new List<DealSettingDto>()).Count == 0) W(App.Translations.ExportImport.DemoNoDealSetting);
    }
}
