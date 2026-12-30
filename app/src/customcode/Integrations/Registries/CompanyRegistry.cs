namespace Closeveo;

public static class CompanyRegistry
{
    public static readonly string[] SupportedCountries = { "CZ", "SK", "DE", "GB" };

    public static bool Supports(string country) => country != null && SupportedCountries.Contains(country);

    public static string CountryOf(string country, string vat, string ico, string zip, string web, string email, string currencyCode)
    {
        return ErpMapper.NormalizeCountry(country)
            ?? ErpMapper.DerivedCountry(vat, ico, zip)
            ?? CountryOfDomain(web)
            ?? CountryOfDomain(EmailDomain(email))
            ?? CountryOfCurrency(currencyCode);
    }

    public static string CountryOf(Company company, string email, string currencyCode) =>
        company == null ? CountryOfCurrency(currencyCode)
            : CountryOf(company.Country, company.VAT, company.ICO, company.ZIP, company.Web, email, currencyCode);

    static readonly Dictionary<string, string> TopLevelDomains = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["cz"] = "CZ",
        ["sk"] = "SK",
        ["de"] = "DE",
        ["uk"] = "GB",
        ["at"] = "AT",
        ["pl"] = "PL",
        ["hu"] = "HU",
        ["ch"] = "CH",
    };

    static readonly HashSet<string> FreeMailDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "seznam.cz", "email.cz", "post.cz", "centrum.cz", "atlas.cz", "volny.cz", "azet.sk", "zoznam.sk",
        "centrum.sk", "gmx.de", "web.de", "t-online.de", "outlook.com", "hotmail.com", "yahoo.com", "icloud.com",
    };

    internal static string CountryOfDomain(string webOrDomain)
    {
        var host = (webOrDomain ?? "").Trim().ToLowerInvariant();
        if (host.Length == 0)
            return null;
        var scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            host = host.Substring(scheme + 3);
        host = host.Split('/', '?', '#', ':')[0].TrimEnd('.');
        if (FreeMailDomains.Contains(host) || host.Length == 0)
            return null;
        var dot = host.LastIndexOf('.');
        if (dot < 0)
            return null;
        return TopLevelDomains.TryGetValue(host.Substring(dot + 1), out var code) ? code : null;
    }

    static string EmailDomain(string email)
    {
        var at = (email ?? "").LastIndexOf('@');
        return at < 0 ? null : email.Substring(at + 1);
    }

    static string CountryOfCurrency(string currencyCode)
    {
        switch ((currencyCode ?? "").Trim().ToUpperInvariant())
        {
            case "CZK": return "CZ";
            case "GBP": return "GB";
            default: return null;
        }
    }

    public sealed class RegistrySettings
    {
        public RegistryEndpoint Ares { get; set; } = new RegistryEndpoint();
        public RegistryEndpoint Rpo { get; set; } = new RegistryEndpoint();
        public RegistryEndpoint OpenRegister { get; set; } = new RegistryEndpoint();
        public RegistryEndpoint CompaniesHouse { get; set; } = new RegistryEndpoint();
    }

    public static async Task<RegistryAnswer> SearchByName(RegistrySettings s, string country, string name, int limit)
    {
        if (string.IsNullOrWhiteSpace(name))
            return RegistryAnswer.Of(null);

        switch (country)
        {
            case "CZ":
                try
                {

                    var subjects = await AresLib.SearchSubjectsByName(name, limit, s.Ares.BaseUrl);
                    if (subjects == null)
                        return RegistryAnswer.Failed(App.Translations.Integrations.AresRefused);
                    return RegistryAnswer.Of(subjects.Select(FromAres));
                }
                catch (Exception ex)
                {
                    return AresFailed(ex);
                }
            case "SK":
                return await RpoLib.SearchByName(s.Rpo, name, limit);
            case "DE":
                return await OpenRegisterLib.SearchByName(s.OpenRegister, name, limit);
            case "GB":
                return await CompaniesHouseLib.SearchByName(s.CompaniesHouse, name, limit);
            case null:
                return RegistryAnswer.Failed(App.Translations.Integrations.RegCountryUnknown);
            default:
                return RegistryAnswer.Failed(Texts.Format(App.Translations.Integrations.RegNoRegister, country, string.Join(", ", SupportedCountries)));
        }
    }

    public static async Task<RegistryAnswer> LookupById(RegistrySettings s, string country, string ico, string registryId)
    {
        if (OpenRegisterLib.IsCompanyId(registryId))
            return await OpenRegisterLib.ById(s.OpenRegister, registryId);

        var number = (ico ?? "").Replace(" ", "").Trim();
        switch (country)
        {
            case "CZ":
                return await Ares(s, number);
            case "SK":
                return await RpoLib.ByIco(s.Rpo, number);
            case "GB":
                return await CompaniesHouseLib.ByNumber(s.CompaniesHouse, number);
            case "DE":
                return RegistryAnswer.Failed(App.Translations.Integrations.RegGermanById);
            case null:
                if (!AresLib.IsValidIco(number))
                    return RegistryAnswer.Of(null);
                var cz = await Ares(s, number);
                return cz.Hits.Count > 0 ? cz : await RpoLib.ByIco(s.Rpo, number);
            default:
                return RegistryAnswer.Failed(Texts.Format(App.Translations.Integrations.RegNoRegister, country, string.Join(", ", SupportedCountries)));
        }
    }

    static async Task<RegistryAnswer> Ares(RegistrySettings s, string ico)
    {
        if (!AresLib.IsValidIco(ico))
            return RegistryAnswer.Of(null);
        try
        {
            var subject = await AresLib.GetSubjectByIco(ico, s.Ares.BaseUrl);
            return RegistryAnswer.Of(subject == null ? null : new[] { FromAres(subject) });
        }
        catch (Exception ex)
        {
            return AresFailed(ex);
        }
    }

    static RegistryAnswer AresFailed(Exception ex)
    {
        var message = ex.Message ?? "";
        if (message.Contains("VYSTUP_PRILIS_MNOHO_VYSLEDKU"))
            return RegistryAnswer.Failed(App.Translations.Integrations.AresTooMany);
        App.Log.Warning($"CompanyRegistry: ARES failed - {message}");
        var firstLine = message.Split('\n')[0].Trim();
        return RegistryAnswer.Failed(Texts.Format(App.Translations.Integrations.AresNoAnswer, firstLine.Length > 200 ? firstLine.Substring(0, 200) + "…" : firstLine));
    }

    public static async Task<RegistryHit> Complete(RegistrySettings s, RegistryHit hit)
    {
        if (hit == null || hit.Source != OpenRegisterLib.Source || hit.VAT != null)
            return hit;
        var detail = await OpenRegisterLib.ById(s.OpenRegister, hit.RegistryId);
        var full = detail.Hits.FirstOrDefault();
        if (full == null)
        {
            if (detail.Problem != null)
                App.Log.Warning($"CompanyRegistry: detail of {hit} not read - {detail.Problem}");
            return hit;
        }
        return full;
    }

    public static RegistryHit FromAres(SubjektApiResponse subject)
    {
        var v = AresLib.ReadSubject(subject);
        if (v == null)
            return null;
        return new RegistryHit
        {
            Source = "ARES",
            Country = string.IsNullOrWhiteSpace(v.Country) ? "CZ" : v.Country,
            Name = v.Name,
            ICO = v.ICO,
            Adress = v.Adress,
            Street = v.Street,
            City = v.City,
            ZIP = v.ZIP,
            HomeNumber = v.HomeNumber,
            ReferenceNumber = v.ReferenceNumber,
            MunicipalDistrict = v.MunicipalDistrict,
            CourtMark = v.CourtMark,
            VAT = v.VAT,
        };
    }

    public static RegistryHit PickExactMatch(string name, IEnumerable<RegistryHit> candidates)
    {
        var norm = InquiryIdentityUtils.NormalizeCompanyName(name);
        var list = (candidates ?? Enumerable.Empty<RegistryHit>()).Where(c => c != null && !string.IsNullOrWhiteSpace(c.Name)).ToList();
        if (norm.Length == 0 || list.Count == 0)
            return null;

        foreach (var pool in new[] { list.Where(c => c.Active).ToList(), list })
        {
            var exact = pool.Where(c => InquiryIdentityUtils.NormalizeCompanyName(c.Name) == norm).ToList();
            if (exact.Count > 0)
                return exact.Count == 1 || exact.Select(Key).Distinct().Count() == 1 ? exact[0] : null;

            var bare = InquiryIdentityUtils.WithoutLegalForm(norm);
            var loose = pool.Where(c => InquiryIdentityUtils.WithoutLegalForm(InquiryIdentityUtils.NormalizeCompanyName(c.Name)) == bare).ToList();
            if (loose.Count > 0)
                return loose.Count == 1 ? loose[0] : null;
        }
        return null;
    }

    static string Key(RegistryHit h) => h.RegistryId ?? h.ICO ?? h.Name;

    public static bool ApplyHit(Company company, RegistryHit hit, bool onlyEmpty)
    {
        if (company == null || hit == null)
            return false;

        bool any = false;
        any |= Put(() => company.Name, x => company.Name = x, hit.Name, onlyEmpty);
        any |= Put(() => company.ICO, x => company.ICO = x, hit.ICO, onlyEmpty);
        any |= Put(() => company.Adress, x => company.Adress = x, hit.Adress, onlyEmpty);
        any |= Put(() => company.Street, x => company.Street = x, hit.Street, onlyEmpty);
        any |= Put(() => company.City, x => company.City = x, hit.City, onlyEmpty);
        any |= Put(() => company.ZIP, x => company.ZIP = x, hit.ZIP, onlyEmpty);
        any |= Put(() => company.Country, x => company.Country = x, hit.Country, onlyEmpty);
        any |= Put(() => company.HomeNumber, x => company.HomeNumber = x, hit.HomeNumber, onlyEmpty);
        any |= Put(() => company.ReferenceNumber, x => company.ReferenceNumber = x, hit.ReferenceNumber, onlyEmpty);
        any |= Put(() => company.MunicipalDistrict, x => company.MunicipalDistrict = x, hit.MunicipalDistrict, onlyEmpty);
        any |= Put(() => company.CourtMark, x => company.CourtMark = x, hit.CourtMark, onlyEmpty);

        any |= Put(() => company.Web, x => company.Web = x, hit.Web, true);
        if (Put(() => company.VAT, x => company.VAT = x, hit.VAT, onlyEmpty))
        {
            company.PayVAT = true;
            any = true;
        }
        return any;
    }

    static bool Put(Func<string> get, Action<string> set, string value, bool onlyEmpty)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var current = get();
        if (onlyEmpty && !string.IsNullOrWhiteSpace(current))
            return false;
        if (string.Equals((current ?? "").Trim(), value.Trim(), StringComparison.Ordinal))
            return false;
        set(value.Trim());
        return true;
    }
}
