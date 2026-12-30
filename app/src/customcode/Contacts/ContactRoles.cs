namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ContactRoles
{
    public const string Approver = "APPROVER";
    public const string Owner = "OWNER";
    public const string Billing = "BILLING";
    public const string Accountant = "ACCOUNTANT";
    public const string Warehouse = "WAREHOUSE";
    public const string Technical = "TECHNICAL";

    public static readonly string[] All = { Approver, Owner, Billing, Accountant, Warehouse, Technical };

    public static (string Text, bool Warning) Summary(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null)
            return ("", false);
        var company = deal.Company;
        var companyContacts = company == null ? new List<Contact>() : db.ContactSet.Where(c => c.Company == company).ToList();
        return Summary(ErpMapper.Contacts(deal, companyContacts));
    }

    public static (string Text, bool Warning) Summary(AppDatabase db, Company company)
    {
        if (db == null || company == null)
            return ("", false);
        var companyContacts = db.ContactSet.Where(c => c.Company == company).ToList();
        return Summary(ErpMapper.Contacts(companyContacts, null));
    }

    private static (string Text, bool Warning) Summary(ErpMapper.ContactChoice choice)
    {
        string Names(string a, string b) => string.Join(", ", choice.Contacts
            .Where(c => c.Data.Roles.Contains(a) || c.Data.Roles.Contains(b))
            .Select(c => c.Data.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n)));
        var approvers = Names(Approver, Owner);
        var invoices = Names(Billing, Accountant);
        var warning = !string.IsNullOrWhiteSpace(choice.Note);
        var nobody = App.Translations.Contacts.RolesNobody;
        var text = Texts.Format(App.Translations.Contacts.RolesSummary, approvers.Length > 0 ? approvers : nobody, invoices.Length > 0 ? invoices : nobody)
            + (warning ? " – " + Texts.Format(App.Translations.Contacts.RolesSummaryWarning, choice.Note) : "");
        return (text, warning);
    }

    public static bool IsKnown(string code) => Array.IndexOf(All, (code ?? "").Trim().ToUpperInvariant()) >= 0;

    public static List<string> Normalize(IEnumerable<string> codes)
    {
        var set = new HashSet<string>((codes ?? Enumerable.Empty<string>()).Select(c => (c ?? "").Trim().ToUpperInvariant()), StringComparer.Ordinal);
        return All.Where(set.Contains).ToList();
    }

    public static List<string> Of(Contact contact)
    {
        if (contact == null)
            return new List<string>();
        var codes = new List<string>();
        foreach (var role in SafeRoles(contact))
            if (role != null && role.Code != Approver && role.Code != Billing)
                codes.Add(role.Code);
        if (contact.Approver)
            codes.Add(Approver);
        if (contact.BillingContact)
            codes.Add(Billing);
        return Normalize(codes);
    }

    public static bool Has(Contact contact, string code) => Of(contact).Contains(code);

    public static bool Set(AppDatabase db, Contact contact, IEnumerable<string> codes)
    {
        if (contact == null)
            return false;
        var wanted = Normalize(codes);
        var changed = false;
        var roles = SafeRoles(contact, db);
        if (roles != null)
        {
            foreach (var role in roles.ToList())
                if (role == null || !wanted.Contains(role.Code))
                {
                    roles.Remove(role);
                    changed = true;
                }
            foreach (var code in wanted)
                if (!roles.Any(r => r != null && r.Code == code))
                {
                    roles.Add(Entry(code));
                    changed = true;
                }
        }
        var approver = wanted.Contains(Approver);
        var billing = wanted.Contains(Billing);
        if (contact.Approver != approver) { contact.Approver = approver; changed = true; }
        if (contact.BillingContact != billing) { contact.BillingContact = billing; changed = true; }
        return changed;
    }

    public static ContactRole Entry(string code) =>
        ContactRole.AllEntries.ToList().FirstOrDefault(e => e.Code == code) ?? throw new BusinessException(Texts.Format(App.Translations.Contacts.UnknownRole, code, string.Join(", ", All)));

    public static string Text(IEnumerable<string> codes) => string.Join(", ", Normalize(codes).Select(c => c.ToLowerInvariant()));

    public static void Sync(AppDatabase db, Contact contact, bool created, bool approverSet, bool billingSet)
    {
        if (contact == null)
            return;
        var roles = SafeRoles(contact, db);
        if (roles == null)
            return;
        var codes = roles.Where(r => r != null).Select(r => r.Code).ToList();
        if (created)
        {
            if (contact.Approver) codes.Add(Approver);
            if (contact.BillingContact) codes.Add(Billing);
        }
        else
        {
            if (approverSet) { codes.Remove(Approver); if (contact.Approver) codes.Add(Approver); }
            if (billingSet) { codes.Remove(Billing); if (contact.BillingContact) codes.Add(Billing); }
        }
        if (Set(db, contact, codes))
            db.SaveChangesWithoutEventPropagation();
    }

    public static string Migrate(AppDatabase db)
    {
        var candidates = db.ContactSet.Where(c => c.Approver || c.BillingContact).Select(c => c.Id).ToList();
        var migrated = 0;
        foreach (var batch in candidates.Select((id, i) => (id, i)).GroupBy(x => x.i / 200, x => x.id))
        {
            var ids = batch.ToList();
            foreach (var contact in db.ContactSet.Where(c => ids.Contains(c.Id)).ToList())
                if (Set(db, contact, Of(contact)))
                    migrated++;
            db.SaveChangesWithoutEventPropagation();
        }
        var withRoles = db.ContactSet.Count(c => c.Roles.Any());
        return $"Contact roles: {migrated} of {candidates.Count} contacts with the Approver / Billing contact flag migrated into Roles; {withRoles} contacts have roles.";
    }

    public const string DocOffer = "OFFER";
    public const string DocOrder = "ORDER";
    public const string DocInvoice = "INVOICE";
    public const string DocDeliveryNote = "DELIVERY_NOTE";

    public static List<string> FlowErpDocuments(IEnumerable<string> roles)
    {
        var r = Normalize(roles);
        var docs = new List<string>();
        if (r.Contains(Approver) || r.Contains(Owner)) { docs.Add(DocOffer); docs.Add(DocOrder); }
        if (r.Contains(Billing) || r.Contains(Accountant)) docs.Add(DocInvoice);
        if (r.Contains(Warehouse)) docs.Add(DocDeliveryNote);
        return docs;
    }

    public static List<string> FromFlowErpDocuments(IEnumerable<string> documents)
    {
        var d = new HashSet<string>((documents ?? Enumerable.Empty<string>()).Select(x => (x ?? "").Trim().ToUpperInvariant()));
        var roles = new List<string>();
        if (d.Contains(DocOffer) || d.Contains(DocOrder)) roles.Add(Approver);
        if (d.Contains(DocInvoice)) roles.Add(Billing);
        if (d.Contains(DocDeliveryNote)) roles.Add(Warehouse);
        return roles;
    }

    private static readonly (string Primary, string[] Members)[] ErpGroups =
    {
        (Approver, new[] { Approver, Owner }),
        (Billing, new[] { Billing, Accountant }),
        (Warehouse, new[] { Warehouse }),
    };

    public static List<string> MergeFromErp(IEnumerable<string> crmRoles, IEnumerable<string> erpRoles)
    {
        var result = Normalize(crmRoles);
        var erp = Normalize(erpRoles);
        foreach (var (primary, members) in ErpGroups)
        {
            var erpHas = members.Any(erp.Contains);
            var crmHas = members.Any(result.Contains);
            if (erpHas && !crmHas)
                result.Add(primary);
            else if (!erpHas && crmHas)
                result.RemoveAll(members.Contains);
        }
        return Normalize(result);
    }

    public static T ApprovalContact<T>(IEnumerable<T> contacts, Func<T, IEnumerable<string>> rolesOf) where T : class
    {
        var list = (contacts ?? Enumerable.Empty<T>()).Where(c => c != null).ToList();
        return list.FirstOrDefault(c => Normalize(rolesOf(c)).Contains(Approver)) ?? list.FirstOrDefault(c => Normalize(rolesOf(c)).Contains(Owner));
    }

    public static T InvoiceRecipient<T>(IEnumerable<T> contacts, Func<T, IEnumerable<string>> rolesOf) where T : class
    {
        var list = (contacts ?? Enumerable.Empty<T>()).Where(c => c != null).ToList();
        foreach (var role in new[] { Billing, Accountant, Approver })
        {
            var hit = list.FirstOrDefault(c => Normalize(rolesOf(c)).Contains(role));
            if (hit != null)
                return hit;
        }
        return null;
    }

    private static ICollection<ContactRole> SafeRoles(Contact contact, AppDatabase db = null)
    {
        try
        {
            var roles = contact.Roles;
            if (roles != null || db == null)
                return roles ?? new List<ContactRole>();

            db.SaveChangesWithoutEventPropagation();
            var id = contact.Id;
            return db.ContactSet.FirstOrDefault(c => c.Id == id)?.Roles;
        }
        catch (Exception)
        {
            return db == null ? new List<ContactRole>() : null;
        }
    }
}
