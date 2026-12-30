namespace Closeveo;

public static class InquiryIdentityUtils
{

    internal sealed class IdentityFacts
    {
        public string FirstName { get; set; } = "";
        public string Surname { get; set; } = "";
        public string Role { get; set; } = "";
        public string Email { get; set; } = "";
        public string Phone { get; set; } = "";
        public string CompanyName { get; set; } = "";
        public string CompanyIco { get; set; } = "";
        public string CompanyVat { get; set; } = "";
        public string CompanyWeb { get; set; } = "";
        public string CompanyCity { get; set; } = "";
        public string Quote { get; set; } = "";

        public List<string> Rejected { get; } = new List<string>();

        public bool IsEmpty =>
            string.IsNullOrEmpty(FirstName) && string.IsNullOrEmpty(Surname) && string.IsNullOrEmpty(Role)
            && string.IsNullOrEmpty(Email) && string.IsNullOrEmpty(Phone)
            && string.IsNullOrEmpty(CompanyName) && string.IsNullOrEmpty(CompanyIco)
            && string.IsNullOrEmpty(CompanyVat) && string.IsNullOrEmpty(CompanyWeb)
            && string.IsNullOrEmpty(CompanyCity);

        public string Get(string key)
        {
            switch (key)
            {
                case "contact_first_name": return FirstName ?? "";
                case "contact_surname": return Surname ?? "";
                case "contact_role": return Role ?? "";
                case "contact_email": return Email ?? "";
                case "contact_phone": return Phone ?? "";
                case "company_name": return CompanyName ?? "";
                case "company_ico": return CompanyIco ?? "";
                case "company_vat": return CompanyVat ?? "";
                case "company_web": return CompanyWeb ?? "";
                case "company_city": return CompanyCity ?? "";
                default: return "";
            }
        }

        public bool Has(string key) => !string.IsNullOrEmpty(Get(key));
    }

    internal sealed class IdentityReport
    {
        public Contact Contact { get; set; }
        public Company Company { get; set; }

        public bool ContactCreated { get; set; }
        public bool CompanyCreated { get; set; }
        public List<string> Notes { get; } = new List<string>();
        public bool Changed => Notes.Count > 0;

        public int FilledCount => Notes.Count;
        public override string ToString() => Notes.Count == 0 ? "nothing to fill" : string.Join(", ", Notes);
    }

    internal const string IdentityOutputContract =
        "OUTPUT FORMAT - return ONLY a JSON object with exactly these keys, no other text and no code fences:\n"
        + "{\"contact_first_name\": \"\", \"contact_surname\": \"\", \"contact_role\": \"\", \"contact_email\": \"\", "
        + "\"contact_phone\": \"\", \"company_name\": \"\", \"company_ico\": \"\", \"company_vat\": \"\", "
        + "\"company_web\": \"\", \"company_city\": \"\", \"evidence_quote\": \"\"}\n"
        + "A key whose value is not stated stays an empty string.";

    public static bool ExtractFromEvidence(AppDatabase db, Activity call)
    {
        if (call == null || ActivityUtils.IsCancelled(call))
            return false;
        if (call.Type != ActivityType.PhoneCall && call.Type != ActivityType.Meeting)
            return false;

        var deal = call.Deal;
        if (!TakesIdentity(deal))
            return false;

        var evidence = ActivityEvidence.CallEvidence(db, call);
        if (string.IsNullOrWhiteSpace(evidence))
            return false;

        var contact = deal.Contact;
        var company = deal.Company ?? contact?.Company;

        var widgets = WidgetValues(call.ApiPayload);
        var widgetFacts = FactsFromKeys(widgets);
        if (widgetFacts.Rejected.Count > 0)
            App.Log.Warning($"InquiryIdentity: deal '{deal.Name}' - the call script of '{call.Name}' holds "
                + $"{widgetFacts.Rejected.Count} invalid identity value(s): {string.Join("; ", widgetFacts.Rejected)}");

        var missing = MissingFields(contact, company).Where(k => !widgetFacts.Has(k)).ToList();
        var facts = widgetFacts;

        if (missing.Count == 0)
        {
            App.Log.Info($"InquiryIdentity: deal '{deal.Name}' - contact and company are complete"
                + (widgetFacts.IsEmpty ? "" : " with the call script") + ", the model is not asked.");
            if (widgetFacts.IsEmpty)
                return false;
        }
        else
        {
            var input = BuildInput(call, deal, contact, company, missing, evidence,
                ActivityUtils.SummaryOf(db, call), widgets);

            string answer = null;
            try
            {
                var setting = PromptLookup.Require(db, DefaultPromptFor.LEAD_IDENTITY, null, "the inquiry identity (contact and company from a call)");
                answer = ActivityAi.RunAiTracked(db, call,
                    () => ActivityAi.RunPrompt(db, setting, input, IdentityOutputContract, "the inquiry identity"));
            }
            catch (Exception ex)
            {
                App.Log.Error($"InquiryIdentity: deal '{deal.Name}' ← call '{call.Name}' - the model call failed "
                    + $"({ex.Message}), only the call script is used.", ex);
            }

            var modelFacts = answer == null ? null : ParseFacts(answer);
            if (answer != null && modelFacts == null)
                App.Log.Warning($"InquiryIdentity: deal '{deal.Name}' ← call '{call.Name}' - the model did not return a JSON object; "
                    + $"the answer started with: {ActivityUtils.Truncate(answer, 160)}");
            if (modelFacts != null)
            {
                if (modelFacts.Rejected.Count > 0)
                    App.Log.Warning($"InquiryIdentity: deal '{deal.Name}' - discarded {modelFacts.Rejected.Count} value(s): "
                        + string.Join("; ", modelFacts.Rejected));
                facts = Merge(widgetFacts, modelFacts);
            }

            if (facts.IsEmpty)
            {
                App.Log.Info($"InquiryIdentity: deal '{deal.Name}' ← call '{call.Name}' - the evidence names none of the "
                    + $"missing facts ({string.Join(", ", missing)}).");
                return false;
            }
        }

        var owner = deal.Owner
            ?? deal.InquirySource?.DefaultUser
            ?? ActivityUtils.SafeAssignedTo(call);

        var report = ApplyIdentity(db, deal, facts, owner, registryByName: true);
        if (report.Changed)
        {
            db.SaveChangesWithoutEventPropagation();

            App.Log.Info($"InquiryIdentity: deal '{deal.Name}' ← call '{call.Name}' [filled {report.FilledCount} of {missing.Count} missing facts]: {report}"
                + (string.IsNullOrWhiteSpace(facts.Quote) ? "" : $" — \"{ActivityUtils.Truncate(facts.Quote, 200)}\""));
        }
        else
        {
            App.Log.Info($"InquiryIdentity: deal '{deal.Name}' ← call '{call.Name}' - nothing new to fill.");
        }

        return report.Changed;
    }

    private static bool TakesIdentity(Deal deal) => deal?.InquirySource != null && DealChooser.IsLive(deal);

    public static bool EnsureDealIdentity(AppDatabase db, Deal deal, Activity activity = null)
    {
        if (db == null || !TakesIdentity(deal))
            return false;

        var picked = deal.Company == null ? activity?.Company : null;
        if (picked != null)
            deal.Company = picked;

        var facts = FactsFromKeys(WidgetValues(activity?.ApiPayload));
        var report = facts.IsEmpty
            ? new IdentityReport()
            : ApplyIdentity(db, deal, facts, deal.Owner ?? deal.InquirySource?.DefaultUser, registryByName: false);
        if (picked != null)
            report.Notes.Add($"deal → company '{picked.Name}' (from the activity)");
        if (!report.Changed)
            return false;

        db.SaveChanges();
        App.Log.Info($"InquiryIdentity: deal '{deal.Name}' ← activity '{activity?.Name}': {report}");
        return true;
    }

    internal static List<string> MissingFields(Contact contact, Company company)
    {
        var missing = new List<string>();

        bool personKnown = contact != null
            && !(string.IsNullOrWhiteSpace(contact.Name) && string.IsNullOrWhiteSpace(contact.Surname));
        if (!personKnown)
        {
            missing.Add("contact_first_name");
            missing.Add("contact_surname");
        }
        if (string.IsNullOrWhiteSpace(contact?.Role)) missing.Add("contact_role");
        if (string.IsNullOrWhiteSpace(contact?.Email)) missing.Add("contact_email");
        if (string.IsNullOrWhiteSpace(contact?.Phone)) missing.Add("contact_phone");

        if (IsPlaceholderCompany(company) || string.IsNullOrWhiteSpace(company?.Name)) missing.Add("company_name");
        if (string.IsNullOrWhiteSpace(company?.ICO)) missing.Add("company_ico");
        if (string.IsNullOrWhiteSpace(company?.VAT)) missing.Add("company_vat");
        if (string.IsNullOrWhiteSpace(company?.Web)) missing.Add("company_web");
        if (string.IsNullOrWhiteSpace(company?.City)) missing.Add("company_city");

        return missing;
    }

    private static string BuildInput(Activity call, Deal deal, Contact contact, Company company,
        List<string> missing, string evidence, string summary, IReadOnlyDictionary<string, string> widgets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Already known (do not repeat):");
        sb.AppendLine($"- deal name: {deal.Name}");
        if (contact != null)
            sb.AppendLine($"- contact: {contact.Name} {contact.Surname}, role: {contact.Role}, e-mail: {contact.Email}, phone: {contact.Phone}");
        if (company != null)
            sb.AppendLine($"- company: {company.Name}, IČO: {company.ICO}, VAT: {company.VAT}, web: {company.Web}, city: {company.City}");

        var rep = ActivityUtils.SafeAssignedTo(call);
        if (rep != null && !string.IsNullOrWhiteSpace(rep.Name))
            sb.AppendLine($"- sales rep (OUR side, not the prospect): {rep.Name}");

        sb.AppendLine();
        sb.AppendLine("Missing (fill only these keys): " + string.Join(", ", missing));
        sb.AppendLine();
        sb.AppendLine(ActivityEvidence.IsSalesNotes(evidence)
            ? "Evidence (rep's written notes, no recording):"
            : "Evidence (call transcript):");
        sb.AppendLine(evidence);

        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine();
            sb.AppendLine("Summary:");
            sb.AppendLine(summary);
        }

        var notes = (widgets ?? new Dictionary<string, string>())
            .Where(kv => !IdentityKeys.Contains(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToList();
        if (notes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Rep's notes in the call script (field: value) — evidence as well:");
            foreach (var kv in notes)
                sb.AppendLine($"- {kv.Key}: {ActivityUtils.Truncate(kv.Value, 300)}");
        }
        return sb.ToString();
    }

    private static readonly System.Text.RegularExpressions.Regex EmailRegex =
        new System.Text.RegularExpressions.Regex(@"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex VatRegex =
        new System.Text.RegularExpressions.Regex(@"^[A-Z]{2}[0-9A-Z]{8,12}$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private const int ShortTextMaxLength = 80;

    internal static IdentityFacts ParseFacts(string answer)
    {
        var json = ActivityUtils.ParseJsonObject(answer);
        return json == null ? null : FactsFromKeys(json);
    }

    internal static IdentityFacts FactsFromKeys(IReadOnlyDictionary<string, string> json)
    {
        var f = new IdentityFacts();
        if (json == null)
            return f;
        string Get(string key) => json.TryGetValue(key, out var v) ? Clean(v) : "";

        f.FirstName = PersonNameOrEmpty(Get("contact_first_name"), "contact_first_name", f.Rejected);
        f.Surname = PersonNameOrEmpty(Get("contact_surname"), "contact_surname", f.Rejected);
        f.Role = ShortTextOrEmpty(Get("contact_role"), "contact_role", f.Rejected);
        f.Email = EmailOrEmpty(Get("contact_email"), f.Rejected);
        f.Phone = PhoneOrEmpty(Get("contact_phone"), f.Rejected);
        f.CompanyName = ShortTextOrEmpty(Get("company_name"), "company_name", f.Rejected);
        f.CompanyIco = IcoOrEmpty(Get("company_ico"), f.Rejected);
        f.CompanyVat = VatOrEmpty(Get("company_vat"), f.Rejected);
        f.CompanyWeb = WebOrEmpty(Get("company_web"), f.Rejected);
        f.CompanyCity = ShortTextOrEmpty(Get("company_city"), "company_city", f.Rejected);
        f.Quote = ActivityUtils.Truncate(Get("evidence_quote"), 300);
        return f;
    }

    private static string Clean(string s) =>
        System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"\s+", " ");

    private static string PersonNameOrEmpty(string v, string key, List<string> rejected)
    {
        if (v.Length == 0) return "";
        if (v.Length > ShortTextMaxLength || v.Any(char.IsDigit) || v.Contains('@'))
        {
            rejected.Add($"{key}='{ActivityUtils.Truncate(v, 40)}' (not a person's name)");
            return "";
        }
        return v;
    }

    private static string ShortTextOrEmpty(string v, string key, List<string> rejected)
    {
        if (v.Length == 0) return "";
        if (v.Length > ShortTextMaxLength)
        {
            rejected.Add($"{key}='{ActivityUtils.Truncate(v, 40)}' (too long for the field)");
            return "";
        }
        return v;
    }

    internal static string EmailOrEmpty(string v, List<string> rejected)
    {
        if (v.Length == 0) return "";
        var email = v.Trim().TrimEnd('.').ToLowerInvariant();
        if (!EmailRegex.IsMatch(email))
        {
            rejected.Add($"contact_email='{ActivityUtils.Truncate(v, 40)}' (not an e-mail address)");
            return "";
        }
        return email;
    }

    internal static string PhoneOrEmpty(string v, List<string> rejected)
    {
        if (v.Length == 0) return "";
        var e164 = PhoneUtils.ToE164(v) ?? "";
        var digits = Digits(e164);
        if (!e164.StartsWith("+") || digits.Length < 9 || digits.Length > 15)
        {
            rejected.Add($"contact_phone='{ActivityUtils.Truncate(v, 40)}' (no country code could be derived)");
            return "";
        }
        return e164;
    }

    internal static string IcoOrEmpty(string v, List<string> rejected)
    {
        if (v.Length == 0) return "";
        var digits = Digits(v);
        if (!AresLib.IsValidIco(digits))
        {
            rejected.Add($"company_ico='{ActivityUtils.Truncate(v, 40)}' (an IČO has exactly 8 digits)");
            return "";
        }
        return digits;
    }

    internal static string VatOrEmpty(string v, List<string> rejected)
    {
        if (v.Length == 0) return "";
        var vat = v.Replace(" ", "").ToUpperInvariant();
        if (!VatRegex.IsMatch(vat))
        {
            rejected.Add($"company_vat='{ActivityUtils.Truncate(v, 40)}' (not a VAT id)");
            return "";
        }
        return vat;
    }

    internal static string WebOrEmpty(string v, List<string> rejected)
    {
        if (v.Length == 0) return "";
        var candidate = v.Trim().TrimEnd('.', '/');
        var withScheme = candidate.Contains("://") ? candidate : "https://" + candidate;
        if (candidate.Contains(' ') || candidate.Contains('@')
            || !Uri.TryCreate(withScheme, UriKind.Absolute, out var uri)
            || !uri.Host.Contains('.'))
        {
            rejected.Add($"company_web='{ActivityUtils.Truncate(v, 40)}' (not a web address)");
            return "";
        }
        return withScheme;
    }

    internal static IdentityReport ApplyIdentity(AppDatabase db, Deal deal, IdentityFacts facts,
        AppUser owner, bool registryByName, bool registry = true, IdentityIndex index = null, Contact known = null,
        Product product = null)
    {
        var report = new IdentityReport();
        if (facts == null)
            return report;

        var main = deal?.Contact ?? known;
        var renameable = HasAutomaticName(deal);
        var firstName = (facts.FirstName ?? "").Trim();
        var surname = (facts.Surname ?? "").Trim();
        var email = (facts.Email ?? "").Trim();
        var phone = (facts.Phone ?? "").Trim();
        var knownEmail = FirstNonEmpty(email, main?.Email);

        var companyName = (facts.CompanyName ?? "").Trim();
        var companyIco = Digits(facts.CompanyIco);

        var company = deal?.Company;
        if (company == null && deal != null && !IsPlaceholderCompany(deal.Contact?.Company))
            company = deal.Contact?.Company;
        company ??= index != null ? index.Find(companyIco, companyName) : FindCompany(db, companyIco, companyName);

        var placeholder = IsPlaceholderCompany(company);
        string renamedFrom = null;
        if (placeholder)
        {
            var realName = (facts.CompanyName ?? "").Trim();
            var realIco = Digits(facts.CompanyIco);
            if (realName.Length > 0 && NormalizeCompanyName(realName) == NormalizeCompanyName(company.Name))
                realName = "";
            if (realName.Length > 0 || realIco.Length > 0)
            {
                var existing = FindRealCompany(db, realIco, realName, company);
                if (existing != null)
                {
                    if (deal != null && deal.Company == company)
                        deal.Company = existing;
                    report.Notes.Add($"temporary company '{company.Name}' -> existing company '{existing.Name}'");
                    company = existing;
                }
                else
                {
                    renamedFrom = company.Name;

                    company.Name = realName;
                    if (realIco.Length > 0)
                        company.ICO = realIco;

                    company.Placeholder = false;
                    report.Notes.Add($"temporary company '{renamedFrom}' renamed to '{(realName.Length > 0 ? realName : realIco)}'");
                }
                placeholder = false;
            }
        }

        if (company == null && (companyName.Length > 0 || companyIco.Length > 0))
        {
            company = db.CompanySet.Add(new Company
            {
                Name = companyName,
                ICO = companyIco,

                Web = facts.CompanyWeb.Length == 0 && deal != null ? InquiryUtils.CompanyWebFromEmail(knownEmail) : "",
            });
            report.CompanyCreated = true;
            index?.Add(company);
            report.Notes.Add($"+company '{(companyName.Length > 0 ? companyName : companyIco)}'");
        }
        if (company != null)
        {
            if (Fill(() => company.ICO, v => company.ICO = v, companyIco))
            {
                if (company.Placeholder && Digits(company.ICO).Length > 0)
                    company.Placeholder = false;
                report.Notes.Add("company IČO");
            }
            if (Fill(() => company.VAT, v => company.VAT = v, facts.CompanyVat)) report.Notes.Add("company VAT");
            if (Fill(() => company.Web, v => company.Web = v, facts.CompanyWeb)) report.Notes.Add("company web");
            if (Fill(() => company.City, v => company.City = v, facts.CompanyCity)) report.Notes.Add("company city");

            if (!placeholder)
            {
                if (registry)
                    CompleteFromRegistry(company, report, registryByName, knownEmail,
                        ProductSettings.EffectiveCurrency(deal?.Product ?? product)?.Code);

                if (string.IsNullOrWhiteSpace(company.Name) && renamedFrom != null)
                    company.Name = renamedFrom;
            }
        }
        report.Company = company;

        var otherPerson = deal?.Contact != null && DealContacts.IsOtherPerson(deal, email, firstName, surname);
        var contact = otherPerson
            ? (InquiryUtils.FindContactByEmail(db, email) ?? PhoneUtils.FindContactByPhone(db, phone)
                ?? DealContacts.Of(deal).FirstOrDefault(c => firstName.Length + surname.Length > 0
                    && string.Equals(Join(c.Name, c.Surname), Join(firstName, surname), StringComparison.OrdinalIgnoreCase)))
            : main
                ?? (index != null ? null : InquiryUtils.FindContactByEmail(db, email) ?? PhoneUtils.FindContactByPhone(db, phone));
        if (otherPerson && contact != null && contact.Id == deal.Contact.Id)
            contact = null;

        if (contact == null && (email.Length > 0 || phone.Length > 0 || firstName.Length > 0 || surname.Length > 0))
        {
            if (owner == null)
            {
                report.Notes.Add("contact NOT created (nobody can own it)");
            }
            else
            {
                contact = db.ContactSet.Add(new Contact
                {
                    Name = firstName,
                    Surname = surname,
                    Email = email,
                    Phone = phone,
                    Role = facts.Role ?? "",
                    Company = company,
                    Owner = owner,
                });
                report.ContactCreated = true;
                report.Notes.Add($"+contact '{Join(firstName, surname)}'");
            }
        }
        if (contact != null)
        {
            if (string.IsNullOrWhiteSpace(contact.Name) && string.IsNullOrWhiteSpace(contact.Surname)
                && (firstName.Length > 0 || surname.Length > 0))
            {
                contact.Name = firstName;
                contact.Surname = surname;
                report.Notes.Add("contact name");
            }
            if (Fill(() => contact.Email, v => contact.Email = v, email)) report.Notes.Add("contact e-mail");
            if (Fill(() => contact.Phone, v => contact.Phone = v, phone)) report.Notes.Add("contact phone");
            if (Fill(() => contact.Role, v => contact.Role = v, facts.Role)) report.Notes.Add("contact role");
            if (company != null && contact?.Company == null)
            {
                contact.Company = company;
                report.Notes.Add("contact → company");
            }
            else if (company != null && !placeholder && contact.Company != company
                && IsPlaceholderCompany(contact.Company))
            {

                contact.Company = company;
                report.Notes.Add("contact → company (was the temporary one)");
            }
        }
        report.Contact = contact;

        if (deal != null)
        {
            if (contact != null && deal?.Contact == null)
            {
                deal.Contact = contact;
                report.Notes.Add("deal → contact");
            }
            else if (contact != null && otherPerson && DealContacts.Add(db, deal, contact))
            {
                report.Notes.Add($"deal → further contact '{Join(contact.Name, contact.Surname)}' (main contact kept)");
            }
            if (company != null && deal?.Company == null)
            {
                deal.Company = company;
                report.Notes.Add("deal → company");
            }
            var better = company != null && !IsPlaceholderCompany(company) ? (company.Name ?? "").Trim() : "";
            if (better.Length == 0)
                better = Join(deal.Contact?.Name, deal.Contact?.Surname);
            if (renameable && better.Length > 0 && !string.Equals((deal.Name ?? "").Trim(), better, StringComparison.Ordinal))
            {
                deal.Name = better;
                report.Notes.Add($"deal name → '{better}'");
            }
        }

        return report;
    }

    private static bool HasAutomaticName(Deal deal)
    {
        if (deal?.InquirySource == null)
            return false;
        var name = (deal.Name ?? "").Trim();
        var contact = deal.Contact;
        return name.Length == 0
            || name == Join(contact?.Name, contact?.Surname)
            || name == (contact?.Email ?? "").Trim()
            || name == (contact?.Phone ?? "").Trim()
            || (IsPlaceholderCompany(deal.Company) && name == (deal.Company.Name ?? "").Trim());
    }

    internal static bool IsPlaceholderCompany(Company company)
        => company != null && company.Placeholder && Digits(company.ICO).Length == 0;

    private static Company FindRealCompany(AppDatabase db, string ico, string name, Company except)
    {
        var icoDigits = Digits(ico);
        if (icoDigits.Length > 0)
        {
            var byIco = TenantMatch.Companies(db)
                .Where(c => c.ICO != null && c.ICO != "")
                .AsEnumerable()
                .FirstOrDefault(c => c != except && Digits(c.ICO) == icoDigits);
            if (byIco != null)
                return byIco;
        }

        var norm = NormalizeCompanyName(name);
        if (norm.Length == 0)
            return null;
        return TenantMatch.Companies(db)
            .Where(c => !c.Placeholder && c.Name != null && c.Name != "")
            .AsEnumerable()
            .FirstOrDefault(c => c != except && NormalizeCompanyName(c.Name) == norm);
    }

    internal static Company FindCompany(AppDatabase db, string ico, string name)
    {
        var icoDigits = Digits(ico);
        if (icoDigits.Length > 0)
        {

            var byIco = TenantMatch.Companies(db)
                .Where(c => c.ICO != null && c.ICO != "")
                .AsEnumerable()
                .FirstOrDefault(c => Digits(c.ICO) == icoDigits);
            if (byIco != null)
                return byIco;
        }

        var norm = NormalizeCompanyName(name);
        if (norm.Length == 0)
            return null;

        return TenantMatch.Companies(db)
            .Where(c => !c.Placeholder && c.Name != null && c.Name != "")
            .AsEnumerable()
            .FirstOrDefault(c => NormalizeCompanyName(c.Name) == norm);
    }

    internal sealed class IdentityIndex
    {
        private readonly Dictionary<string, Company> byIco = new Dictionary<string, Company>(StringComparer.Ordinal);
        private readonly Dictionary<string, Company> byName = new Dictionary<string, Company>(StringComparer.Ordinal);

        public static IdentityIndex Load(AppDatabase db)
        {
            var index = new IdentityIndex();
            foreach (var company in TenantMatch.Companies(db).AsEnumerable())
                index.Add(company);
            return index;
        }

        public void Add(Company company)
        {
            if (company == null)
                return;
            var ico = Digits(company.ICO);
            if (ico.Length > 0 && !byIco.ContainsKey(ico))
                byIco[ico] = company;
            var name = company.Placeholder ? "" : NormalizeCompanyName(company.Name);
            if (name.Length > 0 && !byName.ContainsKey(name))
                byName[name] = company;
        }

        public Company Find(string ico, string name)
        {
            var digits = Digits(ico);
            if (digits.Length > 0 && byIco.TryGetValue(digits, out var byNumber))
                return byNumber;
            var norm = NormalizeCompanyName(name);
            return norm.Length > 0 && byName.TryGetValue(norm, out var named) ? named : null;
        }
    }

    internal static string NormalizeCompanyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";

        var decomposed = name.Trim().ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static readonly System.Text.RegularExpressions.Regex LegalFormSuffix =
        new System.Text.RegularExpressions.Regex(
            @"\s+(s ?r ?o|spol s ?r ?o|a ?s|v ?o ?s|k ?s|z ?s|z ?u|o ?p ?s|druzstvo|statni podnik|s ?e"
            + @"|gmbh co kg|gmbh|ag co kg|ag|ug haftungsbeschrankt|ug|kg|ohg|e ?k|e ?v|kgaa"
            + @"|ltd|limited|plc|llp|lp)$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string WithoutLegalForm(string normalizedName) =>
        LegalFormSuffix.Replace(normalizedName ?? "", "").Trim();

    internal static SubjektApiResponse PickExactMatch(string name, List<SubjektApiResponse> candidates)
    {
        var norm = NormalizeCompanyName(name);
        if (norm.Length == 0 || candidates == null || candidates.Count == 0)
            return null;

        var exact = candidates.FirstOrDefault(c => NormalizeCompanyName(c?.ObchodniJmeno) == norm);
        if (exact != null)
            return exact;

        var bare = WithoutLegalForm(norm);
        var loose = candidates.Where(c => WithoutLegalForm(NormalizeCompanyName(c?.ObchodniJmeno)) == bare).ToList();
        return loose.Count == 1 ? loose[0] : null;
    }

    private static void CompleteFromRegistry(Company company, IdentityReport report, bool byName, string email, string currencyCode)
    {
        if (company == null)
            return;

        var country = CompanyRegistry.CountryOf(company, email, currencyCode);
        try
        {
            var s = CompanyRegistryActions.Settings();
            RegistryHit hit = null;
            var hasNumber = AresLib.IsValidIco(company.ICO) || OpenRegisterLib.IsCompanyId(company.RegistryId)
                || (country == "GB" && !string.IsNullOrWhiteSpace(company.ICO));

            if (hasNumber)
            {
                if (!string.IsNullOrWhiteSpace(company.Adress) && !string.IsNullOrWhiteSpace(company.VAT)
                    && !string.IsNullOrWhiteSpace(company.Name))
                    return;
                var answer = CompanyRegistry.LookupById(s, country, company.ICO, company.RegistryId).GetAwaiter().GetResult();
                if (answer.Problem != null)
                    App.Log.Warning($"InquiryIdentity: register lookup of '{company.Name}' ({company.ICO ?? company.RegistryId}) - {answer.Problem}");
                hit = answer.Hits.FirstOrDefault();
            }
            else if (byName && !string.IsNullOrWhiteSpace(company.Name))
            {
                if (country == null)
                {
                    App.Log.Info($"InquiryIdentity: no country is known for '{company.Name}' - no register is searched by name.");
                    return;
                }
                if (!CompanyRegistry.Supports(country))
                    return;
                var answer = CompanyRegistry.SearchByName(s, country, company.Name, 5).GetAwaiter().GetResult();
                if (answer.Problem != null)
                    App.Log.Warning($"InquiryIdentity: register search for '{company.Name}' ({country}) - {answer.Problem}");
                hit = CompanyRegistry.PickExactMatch(company.Name, answer.Hits);
                if (hit == null && answer.Hits.Count > 0)
                    App.Log.Info($"InquiryIdentity: the {country} register has no exact match for '{company.Name}' — candidates: "
                        + string.Join("; ", answer.Hits.Take(5).Select(c => c.ToString()))
                        + ". The number is not guessed.");
                if (hit != null)
                    hit = CompanyRegistry.Complete(s, hit).GetAwaiter().GetResult();
            }

            if (hit == null)
                return;

            var any = CompanyRegistry.ApplyHit(company, hit, onlyEmpty: true);
            if (Fill(() => company.RegistryId, x => company.RegistryId = x, hit.RegistryId))
                any = true;
            if (any)
                report.Notes.Add($"{hit.Source} {hit.ICO ?? hit.RegistryId}");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"InquiryIdentity: register lookup for '{company.Name}' ({company.ICO}, {country ?? "no country"}) failed — {ex.Message}. "
                + "The company is kept as the call described it.");
        }
    }

    internal static bool Fill(Func<string> get, Action<string> set, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (!string.IsNullOrWhiteSpace(get()))
            return false;
        set(value.Trim());
        return true;
    }

    internal static string Digits(string s) =>
        new string((s ?? "").Where(char.IsDigit).ToArray());

    internal static readonly HashSet<string> IdentityKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "contact_first_name", "contact_surname", "contact_role", "contact_email", "contact_phone",
        "company_name", "company_ico", "company_vat", "company_web", "company_city",
    };

    internal static IdentityFacts Merge(IdentityFacts primary, IdentityFacts secondary)
    {
        primary = primary ?? new IdentityFacts();
        if (secondary == null)
            return primary;
        string Pick(string a, string b) => string.IsNullOrEmpty(a) ? (b ?? "") : a;
        var m = new IdentityFacts
        {
            FirstName = Pick(primary.FirstName, secondary.FirstName),
            Surname = Pick(primary.Surname, secondary.Surname),
            Role = Pick(primary.Role, secondary.Role),
            Email = Pick(primary.Email, secondary.Email),
            Phone = Pick(primary.Phone, secondary.Phone),
            CompanyName = Pick(primary.CompanyName, secondary.CompanyName),
            CompanyIco = Pick(primary.CompanyIco, secondary.CompanyIco),
            CompanyVat = Pick(primary.CompanyVat, secondary.CompanyVat),
            CompanyWeb = Pick(primary.CompanyWeb, secondary.CompanyWeb),
            CompanyCity = Pick(primary.CompanyCity, secondary.CompanyCity),
            Quote = Pick(primary.Quote, secondary.Quote),
        };
        m.Rejected.AddRange(primary.Rejected);
        m.Rejected.AddRange(secondary.Rejected);
        return m;
    }

    internal static Dictionary<string, string> WidgetValues(string apiPayload)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(apiPayload) || apiPayload.IndexOf("\"values\"", StringComparison.Ordinal) < 0)
            return result;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(apiPayload);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("values", out var values)
                || values.ValueKind != System.Text.Json.JsonValueKind.Object)
                return result;
            foreach (var p in values.EnumerateObject())
            {
                if (p.Value.ValueKind != System.Text.Json.JsonValueKind.String)
                    continue;
                var v = (p.Value.GetString() ?? "").Trim();
                if (v.Length > 0)
                    result[p.Name] = v;
            }
        }
        catch (Exception)
        {

            return result;
        }
        return result;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        return "";
    }

    private static string Join(string a, string b) =>
        string.Join(" ", new[] { a, b }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
}
