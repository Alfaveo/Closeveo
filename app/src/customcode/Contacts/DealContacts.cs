namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DealContacts
{

    public static IQueryable<Contact> Addable(AppDatabase db, IBusinessContext ctx, Deal deal)
    {

        if (deal == null || deal.Company == null || !Scope.CanView(db, ctx, deal))
            return db.ContactSet.Where(x => x.Id == Guid.Empty);
        var on = deal.Contacts.Select(c => c.Id).ToList();
        if (deal.Contact != null) on.Add(deal.Contact.Id);
        return Scope.Contacts(db.ContactSet, db, ctx).Where(x => x.Company == deal.Company && !on.Contains(x.Id));
    }

    public static string RoleOn(Deal deal, Contact contact)
    {
        if (deal == null || contact == null) return "";
        if (deal.Contact == contact) return App.Translations.Contacts.OnDealMain;
        return deal.Contacts.Any(x => x.Id == contact.Id) ? App.Translations.Contacts.OnDealFurther : "";
    }

    public static List<Contact> Of(Deal deal)
    {
        var list = new List<Contact>();
        if (deal == null)
            return list;
        if (deal.Contact != null)
            list.Add(deal.Contact);
        try
        {
            foreach (var c in deal.Contacts ?? Enumerable.Empty<Contact>())
                if (c != null && !list.Any(x => x.Id == c.Id))
                    list.Add(c);
        }
        catch (Exception ex)
        {

            App.Log.Warning($"DealContacts.Of: contacts of deal '{deal.Name}' could not be read: {ex.Message}");
        }
        return list;
    }

    public static HashSet<Guid> IdsOf(Deal deal) => new HashSet<Guid>(Of(deal).Select(c => c.Id));

    public static bool Has(Deal deal, Contact contact) =>
        deal != null && contact != null && Of(deal).Any(c => c.Id == contact.Id);

    public static Contact ContactOf(Activity activity) =>
        activity?.Contact ?? activity?.Deal?.Contact;

    public static string[] EmailsOf(Activity activity)
    {
        if (activity == null)
            return Array.Empty<string>();
        var list = new List<string> { activity.Contact?.Email };
        list.AddRange(Of(activity.Deal).Select(c => c.Email));
        return list
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();
    }

    public static List<Deal> DealsOfContact(AppDatabase db, Contact contact)
    {
        if (db == null || contact == null)
            return new List<Deal>();

        var deals = db.DealSet.Where(d => d.Contact == contact).ToList();
        var contactId = contact.Id;
        try
        {
            var company = contact.Company;
            var others = company != null
                ? db.DealSet.Where(d => d.Company == company).ToList()
                : db.DealSet.Where(d => d.Contact == null).ToList();
            foreach (var d in others)
                if (!deals.Any(x => x.Id == d.Id) && (d.Contacts ?? Enumerable.Empty<Contact>()).Any(c => c != null && c.Id == contactId))
                    deals.Add(d);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DealContacts.DealsOfContact: the further contacts could not be read: {ex.Message}");
        }
        return deals;
    }

    public static List<Deal> DealsOfCompany(AppDatabase db, Company company) =>
        db == null || company == null ? new List<Deal>() : db.DealSet.Where(d => d.Company == company).ToList();

    private static bool IsActiveStage(DealStage stage)
        => stage != null && stage != DealStage._7WON && stage != DealStage._9LOST && stage != DealStage._8MERGED;

    public static Deal ActiveDealOf(AppDatabase db, Contact contact, bool companyFallback = true)
    {
        if (db == null || contact == null)
            return null;

        var own = DealsOfContact(db, contact);
        var deal = Pick(own);
        if (deal != null || !companyFallback || contact.Company == null)
            return deal;

        var ofCompany = DealsOfCompany(db, contact.Company);
        return ofCompany.Where(d => IsActiveStage(d.DealStage))
            .OrderByDescending(d => d.DealStage?.Probability ?? 0m)
            .ThenByDescending(d => d.DateCreated)
            .FirstOrDefault();
    }

    public static Deal NewestDealOf(AppDatabase db, Contact contact, bool companyFallback = true)
    {
        if (db == null || contact == null)
            return null;
        var own = PickNewest(DealsOfContact(db, contact));
        if (own != null || !companyFallback || contact.Company == null)
            return own;
        return PickNewest(DealsOfCompany(db, contact.Company).Where(d => IsActiveStage(d.DealStage)));
    }

    internal static Deal PickNewest(IEnumerable<Deal> deals)
        => (deals ?? Enumerable.Empty<Deal>())
            .OrderByDescending(d => IsActiveStage(d.DealStage) && d.DealStage != DealStage._0NONE ? 2
                : d.DealStage == DealStage._0NONE ? 1 : 0)
            .ThenByDescending(d => d.DateCreated)
            .FirstOrDefault();

    private static Deal Pick(List<Deal> deals) =>
        deals.Where(d => IsActiveStage(d.DealStage))
            .OrderByDescending(d => d.DealStage?.Probability ?? 0m)
            .ThenByDescending(d => d.DateCreated)
            .FirstOrDefault()
        ?? deals.Where(d => d.DealStage != DealStage._8MERGED)
            .OrderByDescending(d => d.DateCreated)
            .FirstOrDefault()
        ?? deals.OrderByDescending(d => d.DateCreated).FirstOrDefault();

    public static bool Add(AppDatabase db, Deal deal, Contact contact)
    {
        if (deal == null || contact == null)
            return false;
        if (deal.Contact == null)
        {
            deal.Contact = contact;
            return true;
        }
        if (Has(deal, contact))
            return false;
        deal.Contacts.Add(contact);
        return true;
    }

    public static bool Remove(Deal deal, Contact contact)
    {
        if (deal == null || contact == null || deal.Contact?.Id == contact.Id)
            return false;
        var row = deal.Contacts.FirstOrDefault(c => c.Id == contact.Id);
        if (row == null)
            return false;
        deal.Contacts.Remove(row);
        return true;
    }

    public static bool IsOtherPerson(Deal deal, string email, string firstName, string surname)
    {
        var main = deal?.Contact;
        if (main == null)
            return false;
        var e = (email ?? "").Trim();
        var mainEmail = (main.Email ?? "").Trim();
        if (e.Length > 0 && mainEmail.Length > 0)
            return !string.Equals(e, mainEmail, StringComparison.OrdinalIgnoreCase);
        var name = $"{(firstName ?? "").Trim()} {(surname ?? "").Trim()}".Trim();
        var mainName = $"{(main.Name ?? "").Trim()} {(main.Surname ?? "").Trim()}".Trim();
        return name.Length > 0 && mainName.Length > 0 && !string.Equals(name, mainName, StringComparison.OrdinalIgnoreCase);
    }

    public sealed class ErpContact
    {
        public Contact Contact;
        public bool Approver;
        public bool BillingContact;

        public List<string> Roles = new List<string>();

        public string Origin = "";
    }

    public static List<ErpContact> ForErp(Deal deal)
    {
        var rows = new List<ErpContact>();
        if (deal == null)
            return rows;
        void Put(Contact c, string origin)
        {
            if (c == null || rows.Any(r => r.Contact.Id == c.Id))
                return;
            var roles = ContactRoles.Of(c);
            rows.Add(new ErpContact { Contact = c, Roles = roles, Approver = roles.Contains(ContactRoles.Approver), BillingContact = roles.Contains(ContactRoles.Billing), Origin = origin });
        }
        Put(deal.Contact, "main");
        foreach (var c in Of(deal).Skip(deal.Contact == null ? 0 : 1))
            Put(c, "further");
        try
        {
            foreach (var c in deal.Company?.Contacts ?? Enumerable.Empty<Contact>())
                if (c != null && ContactRoles.Of(c).Count > 0)
                    Put(c, "company");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DealContacts.ForErp: company contacts of deal '{deal.Name}' could not be read: {ex.Message}");
        }
        return rows;
    }

    public static string Describe(Deal deal) =>
        string.Join(", ", Of(deal).Select((c, i) => $"{c.Name} {c.Surname}".Trim() + (i == 0 && deal.Contact != null ? " (main)" : "")));
}
