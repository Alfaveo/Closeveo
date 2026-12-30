namespace Closeveo;

using System.Security.Cryptography;

public static class ConfigHash
{
    public static string Hash(params object[] parts)
    {
        var text = string.Join("\u001f", parts.Select(p => p switch
        {
            null => "",
            decimal d => d.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture),
            bool b => b ? "1" : "0",
            _ => p.ToString(),
        }));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    public static string Of(DefaultActivity a)
    {
        if (a == null) return null;
        var rules = (a.ActivityRules ?? Enumerable.Empty<ActivityRules>())
            .Select(r => RuleText(r.ActivityState?.Code, r.MoveToNextStage?.Code,
                (r.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Where(n => n != null).Select(n => n.Id),
                (r.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).Where(t => t != null).Select(t => t.Id)))
            .OrderBy(x => x, StringComparer.Ordinal);
        var implicitAfter = string.Join(",", (a.ImplicitAfterType ?? Enumerable.Empty<ActivityType>()).Select(t => t.Code).OrderBy(x => x));
        var stepKey = StepKeyText(a);
        return stepKey.Length == 0
            ? Hash("activity", a.Name, a.Description, a.EmailSubject, a.ApiUrl, a.ApiPayload, a.Archived, a.AutoComplete, a.ImplicitStep,
                a.PersonalizeByEdits, a.Type?.Code, a.DefaultActivityState?.Code, a.StepOperation?.Code, a.StepInputSource?.Code,
                a.StepVisibility?.Code, a.InputPrompt?.Id, a.OutputPrompt?.Id, a.DocumentTemplate?.Id, a.Product?.Id, implicitAfter,
                string.Join("|", rules))
            : Hash("activity", a.Name, a.Description, a.EmailSubject, a.ApiUrl, a.ApiPayload, a.Archived, a.AutoComplete, a.ImplicitStep,
                a.PersonalizeByEdits, a.Type?.Code, a.DefaultActivityState?.Code, a.StepOperation?.Code, a.StepInputSource?.Code,
                a.StepVisibility?.Code, a.InputPrompt?.Id, a.OutputPrompt?.Id, a.DocumentTemplate?.Id, a.Product?.Id, implicitAfter,
                string.Join("|", rules), "key:" + stepKey);
    }

    internal static string StepKeyText(DefaultActivity a) => a == null || StepKeys.IsDefault(a) ? "" : StepKeys.Of(a);

    internal static string RuleText(string state, string stage, IEnumerable<Guid> nextActivities, IEnumerable<Guid> nextTemplates)
    {
        var text = $"{state}>{stage}>{string.Join(",", (nextActivities ?? Enumerable.Empty<Guid>()).Select(id => id.ToString()).OrderBy(x => x))}";
        var documents = (nextTemplates ?? Enumerable.Empty<Guid>()).Select(id => id.ToString()).OrderBy(x => x).ToList();
        return documents.Count == 0 ? text : text + ">" + string.Join(",", documents);
    }

    public static string Of(PromptSetting p) =>
        p == null ? null : Hash("prompt", p.Name, p.Prompt, p.Archived, p.AIModel?.Id, p.DefaultPromptFor?.Code, p.Product?.Id);

    public static string Of(DocumentTemplate t) =>
        t == null ? null : SettingsOf(t) is var filling && filling.Length == 0

            ? Hash("template", t.Name, t.Body, t.Archived, t.NumberPrefix, t.Signable, t.DocumentType?.Id, t.Product?.Id)
            : Hash("template", t.Name, t.Body, t.Archived, t.NumberPrefix, t.Signable, t.DocumentType?.Id, t.Product?.Id, filling);

    private static string SettingsOf(DocumentTemplate t) => FillingOf(t) + (t.ProductSection ? "|section" : "");

    private static string FillingOf(DocumentTemplate t)
    {
        var rules = (t.DocumentRules ?? Enumerable.Empty<DocumentRule>())
            .Select(r => $"{r.DocumentStatus?.Code}>{r.MoveToNextStage?.Code}>"
                + string.Join(",", (r.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Select(a => a.Id.ToString()).OrderBy(x => x)) + ">"
                + string.Join(",", (r.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).Select(x => x.Id.ToString()).OrderBy(x => x)))
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
        return !DocumentFill.HasOwnSettings(t) && t.DefaultOwner == null && rules.Count == 0
            ? ""
            : Hash(t.FillPrompt?.Id, t.BriefPrompt?.Id, t.FillInput?.Code, t.DefaultOwner?.Id, string.Join("|", rules));
    }

    public static string Of(Product p, IEnumerable<PriceTier> tiers, IEnumerable<PriceItem> items)
    {
        if (p == null) return null;
        var prices = tiers.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => $"{t.Name}:{t.Archived}:" + string.Join(";",
            items.Where(i => i.PriceTier?.Id == t.Id).OrderBy(i => i.Name, StringComparer.Ordinal)
                 .Select(i => Hash(i.Name, i.PriceItemType?.Code, i.Price, i.From, i.To, i.Recurring, i.Optional, i.Unit, i.Description))));
        var rule = OtherProcessText(p);
        return rule.Length == 0
            ? Hash("product", p.Name, p.ParentProduct?.Id, p.Currency?.Code, p.DealSummaryPrompt?.Id, string.Join("|", prices))
            : Hash("product", p.Name, p.ParentProduct?.Id, p.Currency?.Code, p.DealSummaryPrompt?.Id, string.Join("|", prices), rule);
    }

    internal static string OtherProcessText(Product p)
        => p == null || p.ParentProduct != null || p.OtherProcessProduct == null || p.OtherProcessProduct == ProductPlacement.LINKED_DEAL
            ? ""
            : p.OtherProcessProduct.Code;

    public static string Of(InquirySource l) =>
        l == null ? null : Hash("lead", l.Name, l.Archived, l.Product?.Id,
            string.Join(",", (l.DefaultActivities ?? Enumerable.Empty<DefaultActivity>()).Select(a => a.Id.ToString()).OrderBy(x => x)));

    public static string Of(StageCriterion c) =>
        c == null ? null : Hash("criterion", c.Name, StageCriteria.KeyOf(c), c.Question, c.Required, c.Order, c.Archived, c.Product?.Id, c.DealStage?.Code);

    public static string Of(DealSetting d) =>
        d == null ? null : Hash("deal", d.Name, d.Archived, d.Product?.Id, d.DealStage?.Code, d.DefaultActivity?.Id);
}
