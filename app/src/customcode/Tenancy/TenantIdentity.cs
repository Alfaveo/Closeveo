namespace Closeveo;

public static class TenantIdentity
{

    public static Dictionary<string, string> Tokens(Tenant tenant)
    {
        var t = tenant;
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["seller_name"] = (t?.Name ?? "").Trim(),
            ["seller_address"] = Address(t),
            ["seller_street"] = (t?.Street ?? "").Trim(),
            ["seller_city"] = (t?.City ?? "").Trim(),
            ["seller_zip"] = (t?.PostalCode ?? "").Trim(),
            ["seller_country"] = (t?.Country ?? "").Trim(),
            ["seller_ico"] = (t?.IdentificationNumber ?? "").Trim(),
            ["seller_vat"] = (t?.VatIdentificationNumber ?? "").Trim(),
            ["seller_bank"] = (t?.BankAccount ?? "").Trim(),
            ["seller_web"] = (t?.Web ?? "").Trim(),
            ["seller_email"] = (t?.Email ?? "").Trim(),
            ["seller_phone"] = (t?.Phone ?? "").Trim(),
        };
    }

    public static string Address(Tenant tenant)
    {
        if (tenant == null) return "";
        var town = $"{tenant.PostalCode} {tenant.City}".Trim();
        return string.Join(", ", new[] { tenant.Street, town }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
    }

    public static string Fill(string text, Tenant tenant)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf("{{seller_", StringComparison.OrdinalIgnoreCase) < 0)
            return text;
        foreach (var (token, value) in Tokens(tenant))
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\{\{\s*" + token + @"\s*\}\}", _ => value,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return text;
    }

    public sealed class Change
    {
        public string Field;
        public string Label;
        public string Value;
    }

    public static List<Change> Planned(Tenant tenant, FactSheet sheet)
    {
        var list = new List<Change>();
        if (tenant == null || sheet == null)
            return list;
        void Add(string field, string label, string current, string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(current))
                list.Add(new Change { Field = field, Label = label, Value = value.Trim() });
        }

        var name = string.Equals((tenant.Name ?? "").Trim(), (tenant.Code ?? "").Trim(), StringComparison.OrdinalIgnoreCase) ? "" : tenant.Name;
        Add(nameof(Tenant.Name), App.Translations.Research.LabelName, name, sheet.Value("name"));
        Add(nameof(Tenant.IdentificationNumber), App.Translations.Research.LabelRegistrationNumber, tenant.IdentificationNumber, sheet.Value("registration_number"));
        Add(nameof(Tenant.VatIdentificationNumber), App.Translations.Research.LabelVat, tenant.VatIdentificationNumber, sheet.Value("vat"));
        Add(nameof(Tenant.Country), App.Translations.Research.LabelCountry, tenant.Country, sheet.Value("country"));
        Add(nameof(Tenant.Web), App.Translations.Research.LabelWeb, tenant.Web, sheet.Value("web"));
        if (string.IsNullOrWhiteSpace(tenant.Street) && string.IsNullOrWhiteSpace(tenant.City) && string.IsNullOrWhiteSpace(tenant.PostalCode)
            && sheet.Value("street") != null && sheet.Value("city") != null)
        {
            list.Add(new Change { Field = nameof(Tenant.Street), Label = "Street", Value = sheet.Value("street") });
            list.Add(new Change { Field = nameof(Tenant.City), Label = "City", Value = sheet.Value("city") });
            if (sheet.Value("zip") != null)
                list.Add(new Change { Field = nameof(Tenant.PostalCode), Label = "ZIP", Value = sheet.Value("zip") });
        }
        return list;
    }

    public static List<string> Apply(Tenant tenant, IEnumerable<Change> changes)
    {
        var written = new List<string>();
        if (tenant == null) return written;
        foreach (var c in changes ?? Enumerable.Empty<Change>())
        {
            var prop = typeof(Tenant).GetProperty(c.Field);
            if (prop == null || prop.PropertyType != typeof(string)) continue;
            prop.SetValue(tenant, c.Value);
            written.Add(c.Label);
        }
        return written;
    }

    public static List<string> Missing(Tenant tenant)
    {
        var missing = new List<string>();
        if (tenant == null) return missing;
        if (string.IsNullOrWhiteSpace(tenant.Name) || string.Equals(tenant.Name.Trim(), (tenant.Code ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) missing.Add(App.Translations.Tenancy.MissingName);
        if (string.IsNullOrWhiteSpace(tenant.Street) || string.IsNullOrWhiteSpace(tenant.City)) missing.Add(App.Translations.Tenancy.MissingAddress);
        if (string.IsNullOrWhiteSpace(tenant.IdentificationNumber)) missing.Add(App.Translations.Tenancy.MissingRegistrationNumber);
        return missing;
    }
}
