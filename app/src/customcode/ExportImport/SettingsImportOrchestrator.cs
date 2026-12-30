namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class SettingsImportOrchestrator
{
    public sealed class Result
    {
        public bool Ok;
        public bool Refused;
        public string Message = "";
        public SettingsValidator.Report Validation;
        public StepConfigLint.Result Lint;
        public Dictionary<string, (int Imported, int InFile)> Sections = new Dictionary<string, (int, int)>();
        public int Failed => Sections.Values.Sum(s => Math.Max(0, s.InFile - s.Imported));
    }

    public sealed class Options
    {
        public string FileName = "";

        public bool Validate = true;

        public bool DryRun;

        public bool CaptureVersion = true;
        public SettingsValidator.Options Validator = new SettingsValidator.Options();

        public Tenant TargetTenant;

        public bool NewTenant;

        public bool AllowTenantSections;

        public bool ManageSharedCatalog;
    }

    public static SettingsExportDto Parse(string yaml, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(yaml))
        {
            error = App.Translations.ExportImport.ImpFileEmpty;
            return null;
        }
        try
        {
            var data = YamlImportUtils.Deserialize(yaml);
            if (data == null)
                error = App.Translations.ExportImport.ImpFileEmpty;
            else if (SettingsFormat.IsNewer(data))
            {
                error = Texts.Format(App.Translations.ExportImport.ImpNewerFormat, SettingsFormat.Of(data), SettingsFormat.Current);
                return null;
            }
            return data;
        }
        catch (Exception ex)
        {
            error = Texts.Format(App.Translations.ExportImport.ImpNotYaml, ex.Message);
            return null;
        }
    }

    public static Result Run(AppDatabase db, string yaml, Options options = null)
    {
        options ??= new Options();
        var checkOnly = options.NewTenant && options.DryRun;
        var target = options.TargetTenant ?? (checkOnly ? null : TenantConfig.AmbientTenant(db));
        if (target == null && !checkOnly)
            return new Result { Refused = true, Message = App.Translations.ExportImport.ChooseTenantImportIntoMode };
        using (TenantRun.Enter(target))
        using (YamlImportUtils.SharedCatalog(options.ManageSharedCatalog))
            return RunCore(db, yaml, options);
    }

    private static Result RunCore(AppDatabase db, string yaml, Options options)
    {
        var result = new Result();

        var data = Parse(yaml, out var parseError);
        if (data == null)
        {
            result.Refused = true;
            result.Message = parseError;
            App.Log.Error("Settings import: " + parseError);
            return result;
        }

        if ((data.AiModels?.Count ?? 0) == 0 && (data.PromptSettings?.Count ?? 0) == 0
            && (data.Tenants?.Count ?? 0) == 0 && (data.ErpTargets?.Count ?? 0) == 0
            && (data.Products?.Count ?? 0) == 0 && (data.DocumentTemplates?.Count ?? 0) == 0
            && (data.DefaultActivities?.Count ?? 0) == 0 && (data.LeadSettings?.Count ?? 0) == 0
            && (data.DealSettings?.Count ?? 0) == 0 && (data.Tags?.Count ?? 0) == 0
            && (data.StageCriteria?.Count ?? 0) == 0)
        {
            var looksLikeDeals = yaml.Contains("\ndeals:") || yaml.StartsWith("deals:");
            result.Refused = true;
            result.Message = looksLikeDeals
                ? App.Translations.ExportImport.ImpDealExport
                : App.Translations.ExportImport.ImpNoSettings;
            return result;
        }

        data.PromptSettings ??= new List<PromptSettingDto>();
        data.Products ??= new List<ProductSettingsDto>();
        data.DocumentTemplates ??= new List<DocumentTemplateDto>();
        data.DefaultActivities ??= new List<DefaultActivitySettingsDto>();
        data.LeadSettings ??= new List<InquirySourceDto>();
        data.DealSettings ??= new List<DealSettingDto>();
        data.StageCriteria ??= new List<StageCriterionDto>();
        data.Tags ??= new List<TagDto>();
        data.AiModels ??= new List<AiModelDto>();
        data.Tenants ??= new List<TenantDto>();
        data.ErpTargets ??= new List<ErpTargetDto>();
        var refusedSections = new List<string>();
        if (!options.AllowTenantSections && (data.Tenants.Count > 0 || data.ErpTargets.Count > 0))
        {
            refusedSections.Add(Texts.Format(App.Translations.ExportImport.ImpTenantsLeftOut, data.Tenants.Count, data.ErpTargets.Count));
            data.Tenants = new List<TenantDto>();
            data.ErpTargets = new List<ErpTargetDto>();
        }

        if (options.Validate)
        {
            var into = TenantRun.Ambient(db);
            options.Validator.ExistingActivityIds ??= new HashSet<string>(
                Scope.OfTenant(db, into, db.DefaultActivitySet).Select(a => a.Id).ToList().Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase);
            if (options.Validator.ExistingProducts == null)
            {
                var products = Scope.OfTenant(db, into, db.ProductSet).ToList();
                options.Validator.ExistingProducts = new HashSet<string>(

                    products.Select(p => p.Id.ToString()).Concat(products.Select(p => SettingsValidator.NameKey(p.Name))),
                    StringComparer.Ordinal);
            }

            options.Validator.ExistingTemplateIds ??= new HashSet<string>(
                Scope.OfTenant(db, into, db.DocumentTemplateSet).Select(t => t.Id).ToList().Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase);
            result.Validation = SettingsValidator.Validate(data, options.Validator);
            if (!result.Validation.Ok)
            {
                result.Refused = true;
                result.Message = Texts.Format(App.Translations.ExportImport.FileRefusedBeforeAnythingWritten, result.Validation.Summarize());
                App.Log.Warning($"Settings import ({options.FileName}): {result.Message}");
                return result;
            }
        }
        if (options.DryRun)
        {
            result.Ok = true;
            result.Message = App.Translations.ExportImport.ImpDryRun + " "
                + (result.Validation == null ? "" : result.Validation.Summarize());
            return result;
        }

        App.Log.Info($"Settings import: {options.FileName}");

        var tenancyWarnings = new List<string>();
        var tenantByCode = TenantSettingsYaml.ImportTenants(db, data.Tenants, tenancyWarnings);
        var targetByCode = TenantSettingsYaml.ImportErpTargets(db, data.ErpTargets, tenancyWarnings);
        foreach (var w in tenancyWarnings) App.Log.Warning("Settings import: " + w);

        var aiModelByKey = YamlImportUtils.ImportAiModels(db, data.AiModels);

        var promptByKey = YamlImportUtils.ImportPromptSettings(db, data.PromptSettings, new Dictionary<string, Product>(), linkProducts: false, aiModelByKey: aiModelByKey);
        var productByKey = YamlImportUtils.ImportAll(db, data.Products, promptByKey);
        var linkedPromptByKey = YamlImportUtils.ImportPromptSettings(db, data.PromptSettings, productByKey, aiModelByKey: aiModelByKey);
        var templateByKey = YamlImportUtils.ImportDocumentTemplates(db, data.DocumentTemplates, promptByKey, productByKey);

        var activityByKey = YamlImportUtils.ImportDefaultActivities(db, data.DefaultActivities, promptByKey, productByKey, templateByKey, SettingsFormat.Of(data));
        YamlImportUtils.ImportDocumentRules(db, data.DocumentTemplates, templateByKey, activityByKey);
        DocumentConfig.AfterImport(db, data, templateByKey);
        var inquirySourceByKey = YamlImportUtils.ImportInquirySources(db, data.LeadSettings, activityByKey, productByKey);
        var dealSettingByKey = YamlImportUtils.ImportDealSettings(db, data.DealSettings, activityByKey, productByKey);
        var criterionByKey = YamlImportUtils.ImportStageCriteria(db, data.StageCriteria, productByKey);
        var tagByName = YamlImportUtils.ImportTags(db, data.Tags, activityByKey);

        if (data.Tenants.Count > 0) result.Sections["tenants"] = (tenantByCode.Count, data.Tenants.Count);
        if (data.ErpTargets.Count > 0) result.Sections["erp targets"] = (targetByCode.Count, data.ErpTargets.Count);
        result.Sections["ai models"] = (aiModelByKey.Count, data.AiModels.Count);
        result.Sections["prompts"] = (linkedPromptByKey.Count, data.PromptSettings.Count);
        result.Sections["products"] = (productByKey.Count, data.Products.Count);
        result.Sections["document templates"] = (templateByKey.Count, data.DocumentTemplates.Count);
        result.Sections["activities"] = (activityByKey.Count, data.DefaultActivities.Count);
        result.Sections["inquiry sources"] = (inquirySourceByKey.Count, data.LeadSettings.Count);
        result.Sections["deal settings"] = (dealSettingByKey.Count, data.DealSettings.Count);
        if (data.StageCriteria.Count > 0) result.Sections["stage criteria"] = (criterionByKey.Count, data.StageCriteria.Count);
        if (data.Tags.Count > 0) result.Sections["tags"] = (tagByName.Count, data.Tags.Count);

        var detail = string.Join(", ", result.Sections.Select(s => $"{s.Value.Imported}/{s.Value.InFile} {s.Key}"));
        var failed = result.Failed;
        result.Message = failed == 0
            ? Texts.Format(App.Translations.ExportImport.ImpFinished, detail)
            : Texts.Format(App.Translations.ExportImport.ImpFinishedFailed, failed, detail);

        result.Lint = StepConfigLint.LintAndLog(db);
        result.Message += "\n" + StepConfigLint.Summarize(result.Lint);
        if (result.Validation != null && result.Validation.Warnings.Count > 0)
            result.Message += "\n" + Texts.Format(App.Translations.ExportImport.ImpValidator, result.Validation.Summarize());
        if (tenancyWarnings.Count > 0)
            result.Message += "\n" + Texts.Format(App.Translations.ExportImport.ImpTenantsTargets, string.Join(" ", tenancyWarnings));
        if (refusedSections.Count > 0)
            result.Message += "\n" + Texts.Format(App.Translations.ExportImport.ImpNotImported, string.Join("; ", refusedSections));

        result.Ok = failed == 0;

        if (options.CaptureVersion)
        {
            var touched = productByKey.Values
                .Concat(activityByKey.Values.Select(a => a?.Product))
                .Concat(templateByKey.Values.Select(t => t?.Product))
                .Concat(linkedPromptByKey.Values.Select(p => p?.Product))
                .Concat(inquirySourceByKey.Values.Select(l => l?.Product))
                .Concat(dealSettingByKey.Values.Select(d => d?.Product))
                .Concat(criterionByKey.Values.Select(c => c?.Product));
            ConfigurationVersions.CaptureChanged(db, touched, ConfigurationVersions.SourceImport, $"import {options.FileName}".Trim());
        }

        App.Log.Info($"ImportSettings: {result.Message}");
        return result;
    }
}
