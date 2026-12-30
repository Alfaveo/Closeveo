namespace Closeveo;

using System;
using System.Linq;

public static class PhoneUtils
{

    private const int NationalNumberLength = 9;

    public static string Normalize(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return null;

        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length == 0)
            return null;

        if (digits.StartsWith("00"))
            digits = digits.Substring(2);

        var countryCode = TenantConfig.AmbientDefaultCountryCode();
        if (!string.IsNullOrWhiteSpace(countryCode)
            && digits.Length == NationalNumberLength
            && !digits.StartsWith(countryCode))
            digits = countryCode + digits;

        return digits;
    }

    public static string ToE164(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return phone;

        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length == 0)
            return phone;

        if (phone.TrimStart().StartsWith("+"))
            return "+" + digits;

        if (digits.StartsWith("00"))
            return "+" + digits.Substring(2);

        var countryCode = TenantConfig.AmbientDefaultCountryCode();
        if (string.IsNullOrWhiteSpace(countryCode))
            return phone;

        if (digits.Length == NationalNumberLength)
            return "+" + countryCode + digits;

        if (digits.Length == countryCode.Length + NationalNumberLength && digits.StartsWith(countryCode))
            return "+" + digits;

        return phone;
    }

    public static bool Same(string a, string b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        return na != null && nb != null && na == nb;
    }

    public static Contact FindContactByPhone(AppDatabase db, string phone)
    {
        var target = Normalize(phone);
        if (target == null)
            return null;

        return TenantMatch.Contacts(db)
            .Where(c => c.Phone != null && c.Phone != "")
            .AsEnumerable()
            .FirstOrDefault(c => Normalize(c.Phone) == target);
    }

    public static string SearchForm(string phone)
    {
        var terms = new System.Collections.Generic.List<string>();
        void Add(string term)
        {
            if (!string.IsNullOrEmpty(term) && !terms.Contains(term))
                terms.Add(term);
        }

        if (string.IsNullOrWhiteSpace(phone))
            return "";
        var full = Normalize(phone);
        Add(full);
        var countryCode = TenantConfig.AmbientDefaultCountryCode();
        if (full != null && !string.IsNullOrWhiteSpace(countryCode)
            && full.Length == countryCode.Length + NationalNumberLength && full.StartsWith(countryCode))
        {
            var national = full.Substring(countryCode.Length);
            Add(national);
            Add(national.Substring(0, 3));
            Add(national.Substring(3, 3));
            Add(national.Substring(6, 3));
        }
        var group = new System.Text.StringBuilder();
        foreach (var ch in phone + " ")
        {
            if (char.IsDigit(ch))
            {
                group.Append(ch);
                continue;
            }
            Add(group.ToString());
            group.Clear();
        }
        return string.Join(" ", terms);
    }

    public static bool SyncSearch(AppDatabase db, Contact contact)
    {
        if (db == null || contact == null)
            return false;
        var form = SearchForm(contact.Phone);
        if ((contact.PhoneSearch ?? "") == form)
            return false;
        contact.PhoneSearch = form;
        db.SaveChangesWithoutEventPropagation();
        return true;
    }

    public static int FillSearch(AppDatabase db)
    {
        var updated = 0;
        foreach (var c in db.ContactSet.Where(c => (c.Phone != null && c.Phone != "") || (c.PhoneSearch != null && c.PhoneSearch != "")).ToList())
        {
            var form = SearchForm(c.Phone);
            if ((c.PhoneSearch ?? "") == form)
                continue;
            c.PhoneSearch = form;
            updated++;
        }
        if (updated > 0)
            db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"Phone search: {updated} contact(s) updated.");
        return updated;
    }
}
