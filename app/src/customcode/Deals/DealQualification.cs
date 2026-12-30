namespace Closeveo;

using System;

public static class DealQualification
{
    internal const string InquiryCode = "0NONE";
    internal const string LostCode = "9LOST";
    internal const string MergedCode = "8MERGED";

    public static bool IsInquiry(Deal deal) => deal != null && deal.DealStage == DealStage._0NONE;

    public static bool IsDiscardedInquiry(Deal deal)
        => deal != null && deal.DealStage == DealStage._9LOST && deal.QualifiedAt == null;

    public static Deal AddDeal(AppDatabase db, DealStage stage, Action<Deal> initialize)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        return DealImportUtils.AddInState(e => db.DealSet.Add(e), new Deal(), stage ?? DealStage._1SCREENING, initialize);
    }

    internal static DateTime? AtCreation(string stageCode, DateTime created, DateTime now)
    {
        if (string.IsNullOrEmpty(stageCode) || stageCode == InquiryCode || stageCode == MergedCode)
            return null;
        return created.Year < 2000 || created > now ? now : created;
    }

    internal static bool Qualifies(string nextStageCode)
        => !string.IsNullOrEmpty(nextStageCode) && nextStageCode != InquiryCode && nextStageCode != LostCode && nextStageCode != MergedCode;

    internal static string PlaceholderName(string person, string email, string dealName)
    {
        foreach (var candidate in new[] { person, email, dealName })
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        return "";
    }

    internal static bool SameTenant(Tenant a, Tenant b) => a != null && b != null && a.Id == b.Id;

    public static bool OnCreated(Deal deal)
    {
        if (deal == null || deal.QualifiedAt != null)
            return false;
        var at = AtCreation(deal.DealStage?.Code, deal.DateCreated, DateTime.Now);
        if (at == null)
            return false;
        deal.QualifiedAt = at;
        return true;
    }

    public static void OnLeave(AppDatabase db, IBusinessContext ctx, Deal deal, DealStage next)
    {
        if (db == null || deal == null || !Qualifies(next?.Code))
            return;

        var id = deal.Id;
        if (id == Guid.Empty || !db.DealSet.Any(d => d.Id == id))
            return;
        if (deal.QualifiedAt == null)
            deal.QualifiedAt = DateTime.Now;
        EnsureCompany(db, ctx, deal);
    }

    internal static Company EnsureCompany(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null)
            return null;
        if (deal.Company != null)
            return deal.Company;

        var dealTenant = deal.Tenant;
        if (dealTenant == null)
        {
            App.Log.Warning($"DealQualification: deal '{deal.DealNumber}' has no tenant, skipping temporary company.");
            return null;
        }

        var contact = deal.Contact;
        var contactTrusted = contact != null && SameTenant(dealTenant, contact.Tenant);
        if (contactTrusted && contact.Company != null && SameTenant(dealTenant, contact.Company.Tenant))
        {
            deal.Company = contact.Company;
            return deal.Company;
        }

        var person = !contactTrusted ? "" : ((contact.Name ?? "") + " " + (contact.Surname ?? "")).Trim();
        var name = PlaceholderName(person, contactTrusted ? contact.Email : null, deal.Name);
        if (name.Length == 0)
            return null;

        var company = db.CompanySet.Add(new Company
        {
            Name = name,
            Placeholder = true,
            Tenant = dealTenant,
        });
        deal.Company = company;
        if (contactTrusted && contact.Company == null)
            contact.Company = company;
        App.Log.Info($"DealQualification: deal '{deal.DealNumber}' is qualified without a company, it goes under a "
            + "temporary one named after the person until a call or the rep names the real one.");
        return company;
    }
}
