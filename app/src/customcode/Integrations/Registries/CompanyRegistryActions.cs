namespace Closeveo;

public static class CompanyRegistryActions
{

    internal static Func<CompanyRegistry.RegistrySettings> SettingsOverride = null;

    const int Candidates = 10;

    public static CompanyRegistry.RegistrySettings Settings()
    {
        if (SettingsOverride != null)
            return SettingsOverride();
        var defaults = new CompanyRegistry.RegistrySettings
        {
            Ares = new RegistryEndpoint { BaseUrl = "" },
            Rpo = new RegistryEndpoint { BaseUrl = "" },
            OpenRegister = new RegistryEndpoint { BaseUrl = "", ApiKey = "" },
            CompaniesHouse = new RegistryEndpoint { BaseUrl = "", ApiKey = "" },
        };
        return TenantConfig.RegistriesOf(TenantConfig.AmbientTenantId(), defaults);
    }

    public static string CountryOf(AppDatabase db, Company company)
    {
        var email = company == null ? null
            : db.ContactSet.Where(c => c.Company == company && c.Email != null && c.Email != "").Select(c => c.Email).FirstOrDefault();
        var product = company == null ? null
            : db.DealSet.Where(d => d.Company == company && d.Product != null).OrderBy(d => d.DateCreated).Select(d => d.Product).FirstOrDefault();
        var currency = ProductSettings.EffectiveCurrency(product);
        return CompanyRegistry.CountryOf(company, email, currency?.Code);
    }

    public static void LookupIntoCompany(AppDatabase db, Company company)
    {
        if (company == null)
            throw new BusinessException(App.Translations.Integrations.ThereCompany);
        var s = Settings();
        var country = CountryOf(db, company);
        var answer = Run(CompanyRegistry.LookupById(s, country, company.ICO, company.RegistryId));
        if (answer.Problem != null)
            throw new BusinessException(answer.Problem);
        var hit = answer.Hits.FirstOrDefault()
            ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.HasCompanyNumber, RegisterOf(country), company.ICO));
        Adopt(company, Run(CompanyRegistry.Complete(s, hit)));
        App.Log.Info($"CompanyRegistry: '{company.Name}' completed from {hit}.");
    }

    public static void SearchIntoCandidates(AppDatabase db, Company company)
    {
        if (company == null)
            throw new BusinessException(App.Translations.Integrations.ThereCompany);
        var country = CountryOf(db, company) ?? "CZ";
        var hits = Search(country, company.Name);
        Offer(db, company, hits);
    }

    public static Company CreateAndSearch(AppDatabase db, string name)
    {
        var probe = new Company { Name = name ?? "" };
        var country = CompanyRegistry.CountryOf(probe, null, ProductSettings.EffectiveCurrency(null)?.Code) ?? "CZ";
        var hits = string.IsNullOrWhiteSpace(name) ? new List<RegistryHit>() : SearchAllowingNone(country, name);

        var company = db.CompanySet.Add(new Company { Name = name ?? "" });
        db.SaveChanges();
        if (hits.Count > 0)
            Offer(db, company, hits);
        return company;
    }

    public static void Select(AppDatabase db, AresCompany candidate)
    {
        var company = candidate?.Company ?? throw new BusinessException(App.Translations.Integrations.CandidateBelongsCompany);
        var hit = Run(CompanyRegistry.Complete(Settings(), HitOf(candidate)));
        Adopt(company, hit);
        db.AresCompanySet.DeleteRange(db.AresCompanySet.Where(x => x.Company == company));
        App.Log.Info($"CompanyRegistry: '{company.Name}' adopted {hit}.");
    }

    static List<RegistryHit> Search(string country, string name)
    {
        var hits = SearchAllowingNone(country, name);
        if (hits.Count == 0)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.HasCompanyNamed, RegisterOf(country), name));
        return hits;
    }

    static List<RegistryHit> SearchAllowingNone(string country, string name)
    {
        var answer = Run(CompanyRegistry.SearchByName(Settings(), country, name, Candidates));
        if (answer.Problem != null)
            throw new BusinessException(answer.Problem);
        return answer.Hits;
    }

    static void Offer(AppDatabase db, Company company, List<RegistryHit> hits)
    {
        db.AresCompanySet.DeleteRange(db.AresCompanySet.Where(x => x.Company == company));
        if (hits.Count == 1)
        {
            Adopt(company, Run(CompanyRegistry.Complete(Settings(), hits[0])));
            return;
        }
        foreach (var hit in hits)
            db.AresCompanySet.Add(CandidateOf(company, hit));
    }

    static void Adopt(Company company, RegistryHit hit)
    {
        CompanyRegistry.ApplyHit(company, hit, onlyEmpty: false);
        if (!string.IsNullOrWhiteSpace(hit.RegistryId))
            company.RegistryId = hit.RegistryId.Trim();
    }

    internal static AresCompany CandidateOf(Company company, RegistryHit hit) => new AresCompany
    {
        Company = company,
        Name = hit.Name ?? "",
        ICO = hit.ICO ?? "",
        Adress = hit.Adress ?? "",
        Street = hit.Street ?? "",
        City = hit.City ?? "",
        ZIP = hit.ZIP ?? "",
        Country = hit.Country ?? "",
        HomeNumber = hit.HomeNumber ?? "",
        ReferenceNumber = hit.ReferenceNumber ?? "",
        MunicipalDistrict = hit.MunicipalDistrict ?? "",
        CourtMark = hit.CourtMark ?? "",
        VAT = hit.VAT ?? "",
        PayVAT = !string.IsNullOrWhiteSpace(hit.VAT),
        RegistryId = hit.RegistryId ?? "",
        Source = hit.Source ?? "",
    };

    internal static RegistryHit HitOf(AresCompany c) => new RegistryHit
    {

        Source = string.IsNullOrWhiteSpace(c.Source) ? "ARES" : c.Source,
        Country = Empty(c.Country),
        Name = Empty(c.Name),
        ICO = Empty(c.ICO),
        Adress = Empty(c.Adress),
        Street = Empty(c.Street),
        City = Empty(c.City),
        ZIP = Empty(c.ZIP),
        HomeNumber = Empty(c.HomeNumber),
        ReferenceNumber = Empty(c.ReferenceNumber),
        MunicipalDistrict = Empty(c.MunicipalDistrict),
        CourtMark = Empty(c.CourtMark),
        VAT = Empty(c.VAT),
        RegistryId = Empty(c.RegistryId),
    };

    static string RegisterOf(string country)
    {
        switch (country)
        {
            case "CZ": return "ARES";
            case "SK": return "The Slovak register (RPO)";
            case "DE": return "OpenRegister";
            case "GB": return "Companies House";
            default: return "The register";
        }
    }

    static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();

    static string Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
