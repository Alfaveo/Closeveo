namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class IntakeResolver
{
    public sealed class Resolution
    {

        public Contact Contact;

        public string MatchedBy = "";

        public List<Deal> LiveDeals = new List<Deal>();

        public bool ViaCompany;
        public bool Known => Contact != null;
    }

    public sealed class Key
    {
        public Guid Id;

        public string Email = "";

        public string Phone = "";
        public DateTime Created;
    }

    public static string EmailKey(string email) => (email ?? "").Trim().ToLowerInvariant();

    public static string PhoneKey(string phone) => PhoneUtils.Normalize(phone) ?? "";

    public static Key Pick(IEnumerable<Key> rows, string emailKey, string phoneKey, out string matchedBy)
    {
        matchedBy = "";
        var all = (rows ?? Enumerable.Empty<Key>()).Where(r => r != null).ToList();
        emailKey ??= "";
        phoneKey ??= "";

        if (emailKey.Length > 0)
        {
            var byEmail = Oldest(all.Where(r => r.Email == emailKey));
            if (byEmail != null)
            {
                matchedBy = "email";
                return byEmail;
            }
        }

        if (phoneKey.Length > 0)
        {
            var byPhone = Oldest(all.Where(r => r.Phone == phoneKey));
            if (byPhone != null)
            {
                matchedBy = "phone";
                return byPhone;
            }
        }

        return null;
    }

    private static Key Oldest(IEnumerable<Key> rows) => rows.OrderBy(r => r.Created).ThenBy(r => r.Id).FirstOrDefault();

    public static Resolution Resolve(AppDatabase db, Tenant tenant, string email, string phone)
    {
        var result = new Resolution();
        if (db == null)
            return result;

        using var run = tenant != null ? TenantRun.Enter(tenant) : null;

        var emailKey = EmailKey(email);
        var phoneKey = PhoneKey(phone);
        if (emailKey.Length == 0 && phoneKey.Length == 0)
            return result;

        var contacts = new List<Contact>();
        if (emailKey.Length > 0)
            contacts.AddRange(TenantMatch.Contacts(db).Where(c => c.Email != null && c.Email.ToLower() == emailKey).ToList());
        if (contacts.Count == 0 && phoneKey.Length > 0)
            contacts.AddRange(TenantMatch.Contacts(db)
                .Where(c => c.Phone != null && c.Phone != "")
                .AsEnumerable()
                .Where(c => PhoneKey(c.Phone) == phoneKey));

        var picked = Pick(contacts.Select(c => new Key
        {
            Id = c.Id,
            Email = EmailKey(c.Email),
            Phone = PhoneKey(c.Phone),
            Created = c.DateCreated,
        }), emailKey, phoneKey, out var matchedBy);
        if (picked != null)
        {
            result.Contact = contacts.First(c => c.Id == picked.Id);
            result.MatchedBy = matchedBy;
        }

        if (result.Contact != null)
        {
            var own = LiveOf(DealContacts.DealsOfContact(db, result.Contact), tenant);
            if (own.Count == 0 && result.Contact.Company != null && !result.Contact.Company.Placeholder)
            {
                own = LiveOf(DealContacts.DealsOfCompany(db, result.Contact.Company), tenant);
                result.ViaCompany = own.Count > 0;
            }
            result.LiveDeals = own;
        }

        return result;
    }

    private static List<Deal> LiveOf(IEnumerable<Deal> deals, Tenant tenant)
        => (deals ?? Enumerable.Empty<Deal>())
            .Where(d => d != null && DealChooser.IsLive(d))
            .Where(d => DealQualification.SameTenant(tenant, d.Tenant))
            .GroupBy(d => d.Id).Select(g => g.First())
            .ToList();
}
