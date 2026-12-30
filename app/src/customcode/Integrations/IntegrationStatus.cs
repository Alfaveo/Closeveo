namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class IntegrationStatus
{
    public static List<EngineViewUtils.IntegrationRow> Compute(AppDatabase db)
    {
        var rows = new List<EngineViewUtils.IntegrationRow>();

        List<AppUser> users;
        try
        {
            users = db.AppUserSet.Where(u => u.FirefliesToken != null && u.FirefliesToken != "").ToList();
        }
        catch (Exception ex)
        {
            rows.Add(new EngineViewUtils.IntegrationRow { Name = "Fireflies", State = App.Translations.EnginePage.IntUnreadable, Detail = ex.Message, Level = "error" });
            users = new List<AppUser>();
        }
        if (users.Count == 0)
            rows.Add(new EngineViewUtils.IntegrationRow { Name = "Fireflies token", State = App.Translations.EnginePage.IntNone, Detail = App.Translations.EnginePage.IntNoFirefliesToken, Level = "error" });
        foreach (var u in users.OrderByDescending(u => u.FirefliesEnabled).ThenBy(u => u.Name))
        {
            var valid = FirefliesUtils.CheckToken(u.FirefliesToken);
            rows.Add(new EngineViewUtils.IntegrationRow
            {
                Name = $"Fireflies token: {u.Name}",
                State = valid ? "valid" : "rejected",
                Detail = valid
                    ? (u.FirefliesEnabled ? App.Translations.EnginePage.IntTokenChecked : App.Translations.EnginePage.IntTokenUserOff)
                    : App.Translations.EnginePage.IntTokenRejected,
                Level = valid ? "ok" : (u.FirefliesEnabled ? "error" : "warn"),
            });
        }

        foreach (var s in WebhookSignatures.States())
            rows.Add(new EngineViewUtils.IntegrationRow
            {
                Name = $"Webhook signature: {s.Provider}",
                State = s.SecretSet ? "verified" : "unverified",
                Detail = s.SecretSet
                    ? Texts.Format(App.Translations.EnginePage.IntSignatureChecked, s.Header)
                    : Texts.Format(App.Translations.EnginePage.IntNoSecret, s.Provider == WebhookSignatures.ProviderTwilio ? "Settings › Modules › Telephony (Twilio signature token)" : "Settings › Modules › Leads (" + s.Provider + " secret)"),
                Level = s.SecretSet ? "ok" : "warn",
            });

        return rows;
    }
}
