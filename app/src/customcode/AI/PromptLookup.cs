namespace Closeveo;

using System;
using System.Collections.Generic;

public static class PromptLookup
{

    public static PromptSetting Live(PromptSetting prompt) => prompt == null || prompt.Archived ? null : prompt;

    internal static PromptSetting Require(AppDatabase db, DefaultPromptFor role, Product product, string purpose)
    {
        var prompt = Resolve(db, role, product);
        if (prompt != null)
            return prompt;
        throw new BusinessException(MissingMessage(role, product, purpose));
    }

    internal static string MissingMessage(DefaultPromptFor role, Product product, string purpose) =>
        $"No prompt is configured for {purpose}: set up a Prompt Setting with the default role "
        + $"'{role?.Name ?? role?.Code ?? "?"}' ({role?.Code ?? "-"})"
        + (product == null ? "" : $" for the product '{product.Name}' or a global one") + " and an AI Model.";

    public static DefaultPromptFor RoleFor(Activity activity) =>
        activity?.Type == ActivityType.OutgoingEmail ? DefaultPromptFor.EMAILOUT : DefaultPromptFor.DESCRIPTION;

    public static PromptSetting Resolve(AppDatabase db, DefaultPromptFor role, Product product)
    {
        try
        {
            var tenantId = product?.Tenant?.Id ?? TenantConfig.AmbientTenantId();
            var candidates = CandidatesFor(db, role)
                .Where(c => tenantId != null && c.Tenant?.Id == tenantId)
                .ToList();

            foreach (var candidate in candidates)
            {
                if (product != null && candidate?.Product?.Id == product.Id)
                    return candidate;
            }

            foreach (var candidate in candidates)
            {
                if (candidate?.Product == null)
                    return candidate;
            }

            return null;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"PromptLookup: the default prompt for {role?.Code ?? "-"} could not be looked up — {ex.Message}");
            return null;
        }
    }

    public static PromptSetting ResolveFor(AppDatabase db, Activity activity)
    {
        var product = activity?.Deal?.Product
            ?? activity?.Product;
        return Resolve(db, RoleFor(activity), product);
    }

    public static bool HasGlobal(AppDatabase db, DefaultPromptFor role, out string error)
    {
        error = null;
        try
        {
            var tenantId = TenantConfig.AmbientTenantId();
            foreach (var candidate in CandidatesFor(db, role))
            {
                if (candidate?.Product == null && tenantId != null && candidate.Tenant?.Id == tenantId)
                    return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return true;
        }
    }

    private static List<PromptSetting> CandidatesFor(AppDatabase db, DefaultPromptFor role) =>
        db.PromptSettingSet.Where(p => p.DefaultPromptFor == role).ToList()
            .Where(p => !string.IsNullOrWhiteSpace(p.Prompt) && !p.Archived)
            .ToList();
}
