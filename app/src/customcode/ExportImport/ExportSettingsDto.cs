namespace Closeveo;

using System;
using System.Collections.Generic;

public static class SettingsKeyUtils
{
    public static string MakeKey(string name, Guid id)
    {
        var slug = System.Text.RegularExpressions.Regex.Replace(
            (name ?? "").ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrEmpty(slug)) slug = "item";
        return $"{slug}-{id.ToString("N").Substring(0, 6)}";
    }
}

public static class SettingsFormat
{
    public const int Current = 2;

    public const int RuleDocuments = 2;

    public static int Of(SettingsExportDto data) => Math.Max(1, data?.FormatVersion ?? 1);

    public static bool IsNewer(SettingsExportDto data) => Of(data) > Current;
}

public class SettingsExportDto
{

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public int? FormatVersion { get; set; }

    [YamlDotNet.Serialization.YamlMember(Alias = "_enumOptions")]
    public Dictionary<string, List<string>> EnumOptions { get; set; } = new Dictionary<string, List<string>>();

    public List<AiModelDto> AiModels { get; set; } = new List<AiModelDto>();

    public List<TenantDto> Tenants { get; set; } = new List<TenantDto>();
    public List<ErpTargetDto> ErpTargets { get; set; } = new List<ErpTargetDto>();

    public List<PromptSettingDto> PromptSettings { get; set; } = new List<PromptSettingDto>();
    public List<ProductSettingsDto> Products { get; set; } = new List<ProductSettingsDto>();
    public List<DocumentTemplateDto> DocumentTemplates { get; set; } = new List<DocumentTemplateDto>();
    public List<DefaultActivitySettingsDto> DefaultActivities { get; set; } = new List<DefaultActivitySettingsDto>();

    public List<InquirySourceDto> LeadSettings { get; set; } = new List<InquirySourceDto>();
    public List<InquirySourceDto> InquirySources { set => LeadSettings = value; }
    public List<DealSettingDto> DealSettings { get; set; } = new List<DealSettingDto>();

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull | YamlDotNet.Serialization.DefaultValuesHandling.OmitEmptyCollections)]
    public List<StageCriterionDto> StageCriteria { get; set; } = new List<StageCriterionDto>();

    public List<TagDto> Tags { get; set; } = new List<TagDto>();
}

public class TagDto
{
    public Guid? Id { get; set; }
    public string Name { get; set; }

    public string AppliesTo { get; set; }

    public string Colour { get; set; }

    public string ActivityTemplate { get; set; }
    public long? RepeatEveryDays { get; set; }
}

public class AiModelDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string AIProvider { get; set; }

    public string Model { get; set; }
    public long MaxTokens { get; set; }
    public decimal Temperature { get; set; }
    public string Thinking { get; set; }

    public string BackupModelKey { get; set; }
}

public class InquirySourceDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string DefaultActivityKey { get; set; }

    public List<string> DefaultActivitiesKeys { get; set; }

    public string ProductKey { get; set; }

    public string DefaultUserName { get; set; }

    public bool? Notify { get; set; }

    public bool? Archived { get; set; }

}

public class PromptSettingDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }

    public string AiModelKey { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public bool? FullContent { get; set; }

    public string DefaultPromptFor { get; set; }

    public string ProductKey { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Prompt { get; set; }

    public bool? Archived { get; set; }

}

public class ProductSettingsDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }

    public string DealSummaryPromptKey { get; set; }

    public string ParentProductKey { get; set; }

    public string Currency { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public bool? RepPicksPriceItems { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string OtherProcessProduct { get; set; }

    public string ErpTarget { get; set; }
    public string DeliveryApp { get; set; }

    public string Tenant { get; set; }

    public List<PriceTierDto> PriceTiers { get; set; } = new List<PriceTierDto>();

    public string ProductCSSFileName { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string ProductCSSFileContent { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public ProductFileDto Logo { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public ProductFileDto RefLogo { get; set; }
}

public class ProductFileDto
{

    public const int MaxBytes = 2 * 1024 * 1024;

    public string FileName { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Base64 { get; set; }

    public static ProductFileDto From(string fileName, byte[] content) =>
        content == null || content.Length == 0 ? null : new ProductFileDto { FileName = fileName, Base64 = Convert.ToBase64String(content, Base64FormattingOptions.InsertLineBreaks) };

    public static byte[] Decode(ProductFileDto file, out string error)
    {
        error = null;
        if (file == null || string.IsNullOrWhiteSpace(file.Base64))
            return null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(file.Base64); }
        catch (FormatException) { error = $"'{file.FileName}' is not valid base64"; return null; }
        if (bytes.Length > MaxBytes)
        {
            error = $"'{file.FileName}' has {bytes.Length} B, the limit is {MaxBytes} B";
            return null;
        }
        return bytes;
    }
}

public class PriceTierDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }
    public long Order { get; set; }
    public bool? Archived { get; set; }

    public string DeliveryApp { get; set; }
    public List<PriceItemDto> PriceItems { get; set; } = new List<PriceItemDto>();
}

public class PriceItemDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }

    public string PriceItemType { get; set; }

    public decimal Price { get; set; }

    public decimal? From { get; set; }
    public decimal? To { get; set; }
    public long? Count { get; set; }

    public long? Order { get; set; }

    public bool? Optional { get; set; }

    public bool Recurring { get; set; }

    public long? OrderGroup { get; set; }
    public long? BillingMonths { get; set; }
    public bool? ErpAsOffer { get; set; }
    public bool? InvoiceOnCompletion { get; set; }
    public string Unit { get; set; }

    public string Delivery { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Description { get; set; }
}

public class StageCriterionDto
{
    public string Key { get; set; }
    public Guid? Id { get; set; }

    public string Name { get; set; }

    public string CriterionKey { get; set; }

    public string Question { get; set; }
    public string ProductKey { get; set; }

    public string DealStage { get; set; }
    public bool? Required { get; set; }
    public long? Order { get; set; }
    public bool? Archived { get; set; }
}

public class DealSettingDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }
    public string ProductKey { get; set; }
    public string DealStage { get; set; }
    public string DefaultActivityKey { get; set; }

    public bool? Archived { get; set; }

}

public class DefaultActivitySettingsDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }
    public string Type { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Description { get; set; }

    public string ApiUrl { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string ApiPayload { get; set; }

    public string EmailSubject { get; set; }

    public long? DaysOffset { get; set; }

    public long? ExpectedDuration { get; set; }

    public bool? Favorite { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string StepKey { get; set; }

    public bool? Archived { get; set; }

    public string DefaultActivityState { get; set; }

    public string StepOperation { get; set; }
    public string StepVisibility { get; set; }
    public string StepInputSource { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string ApplyTarget { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string ToolName { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string DeliveryChannel { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string DocumentType { get; set; }

    public string DocumentTemplateKey { get; set; }

    public bool? AutoComplete { get; set; }

    public bool? PersonalizeByEdits { get; set; }

    public bool? ImplicitStep { get; set; }
    public List<string> ImplicitAfterTypes { get; set; }

    public string InputPromptKey { get; set; }
    public string OutputPromptKey { get; set; }

    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string NewActivityPromptKey { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string StepPromptKey { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string ActivitySummaryPromptKey { get; set; }
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public string ActivityTranscriptPromptKey { get; set; }

    public string ProductKey { get; set; }

    public string DefaultAssignmentToName { get; set; }

    public List<ActivityResultConfigDto> ActivityResultConfig { get; set; }
}

public class ActivityResultConfigDto
{
    public string ActivityState { get; set; }
    public string MoveToNextStage { get; set; }
    public string DefaultActivityKey { get; set; }
    public List<string> DefaultActivitiesKeys { get; set; } = new List<string>();

    public List<string> NextTemplatesKeys { get; set; }
}

public class DocumentRuleDto
{

    public string DocumentStatus { get; set; }
    public string MoveToNextStage { get; set; }
    public List<string> NextActivitiesKeys { get; set; } = new List<string>();
    public List<string> NextTemplatesKeys { get; set; } = new List<string>();
}

public class DocumentTemplateDto
{
    public string Key { get; set; }

    public Guid? Id { get; set; }

    public string Name { get; set; }

    public string DocumentType { get; set; }

    public string ProductKey { get; set; }

    public string FillPromptKey { get; set; }
    public string BriefPromptKey { get; set; }
    public string FillInput { get; set; }
    public string DefaultOwnerName { get; set; }
    public List<DocumentRuleDto> DocumentRules { get; set; }

    [YamlDotNet.Serialization.YamlMember(ScalarStyle = YamlDotNet.Core.ScalarStyle.Literal)]
    public string Body { get; set; }

    public string NumberPrefix { get; set; }

    public bool? Signable { get; set; }

    public bool? ProductSection { get; set; }

    public long? Order { get; set; }
    public bool? Archived { get; set; }
}
