namespace Closeveo;

using System;
using System.Linq;

public static class FormsUi
{

    public static string Sub(params string[] parts) =>
        string.Join(" · ", (parts ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    private static string Person(Contact contact) =>
        contact == null ? "" : ((contact.Name ?? "") + " " + (contact.Surname ?? "")).Trim();

    private static bool Sees(AppDatabase db, IBusinessContext ctx, ITenantOwned record) =>
        record != null && Scope.CanView(db, ctx, record);

    public static string DealSubtitle(AppDatabase db, IBusinessContext ctx, Deal deal) =>
        !Sees(db, ctx, deal) ? "" : Sub(deal.Name, deal.Company?.Name);

    public static string ContactSubtitle(AppDatabase db, IBusinessContext ctx, Contact contact) =>
        !Sees(db, ctx, contact) ? "" : Sub(Person(contact), contact.Company?.Name);

    public static string ActivitySubtitle(AppDatabase db, IBusinessContext ctx, Activity activity) =>
        !Sees(db, ctx, activity) ? "" : Sub(activity.Name, activity.Deal?.Name);

    public static string TemplateSubtitle(AppDatabase db, IBusinessContext ctx, DefaultActivity template) =>
        template == null || !Scope.CanUse(db, ctx, template) ? "" : Sub(template.Name);

    public static string MailboxSubtitle(AppDatabase db, IBusinessContext ctx, Mailbox mailbox) =>
        !Sees(db, ctx, mailbox) ? "" : Sub(mailbox.Email, mailbox.DisplayName);

    public static string TenantSubtitle(AppDatabase db, IBusinessContext ctx, Tenant tenant) =>
        tenant == null || !Scope.CanUse(db, ctx, tenant) ? "" : Sub(tenant.Code, tenant.Name,
            tenant.Active ? App.Translations.FormsUi.TenantActive : App.Translations.FormsUi.TenantDeactivated);

    public static string TenantName(AppDatabase db, IBusinessContext ctx, Tenant tenant) =>
        tenant == null || !Scope.CanUse(db, ctx, tenant) ? "" : Sub(tenant.Name);

    public static string CurrentTenant(AppDatabase db, IBusinessContext ctx) =>
        Sub(TenantContext.Current(db, ctx)?.Name);

    public static string CurrentTenantNow(AppDatabase db, IBusinessContext ctx)
    {
        var name = CurrentTenant(db, ctx);
        return name == "" ? "" : Texts.Format(App.Translations.FormsUi.Now, name);
    }

    public static string MyEmail(AppDatabase db, IBusinessContext ctx) =>
        TenantContext.AppUserOf(db, ctx)?.Email ?? "";

    public static FieldAddon CurrencyAddon(AppDatabase db, IBusinessContext ctx, Product product)
    {
        var currency = product == null ? null : ProductSettings.EffectiveCurrency(product);
        if (currency == null)
        {
            var code = TenantContext.ForNew(db, ctx)?.DefaultCurrency;
            if (!string.IsNullOrWhiteSpace(code))
                currency = Currency.AllEntries.FirstOrDefault(c => c != Currency.INHERIT
                    && string.Equals(c.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        return currency == null || currency == Currency.INHERIT || string.IsNullOrWhiteSpace(currency.Name)
            ? FieldAddon.None
            : FieldAddon.OfString(currency.Name);
    }
}
