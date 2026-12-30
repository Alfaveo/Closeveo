namespace Closeveo;

public class InquiryUtils
{

    private static readonly HashSet<string> FreeMailDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "seznam.cz", "email.cz", "post.cz", "centrum.cz", "centrum.sk", "atlas.cz",
        "volny.cz", "tiscali.cz", "quick.cz", "outlook.com", "outlook.cz", "hotmail.com", "hotmail.cz", "live.com",
        "msn.com", "icloud.com", "me.com", "mac.com", "yahoo.com", "yahoo.co.uk", "aol.com", "proton.me",
        "protonmail.com", "gmx.com", "gmx.de", "gmx.net", "web.de", "azet.sk", "zoznam.sk", "pobox.sk", "o2.pl",
        "wp.pl", "interia.pl", "onet.pl", "mail.com", "yandex.com", "yandex.ru", "mail.ru",
    };

    internal static string CompanyWebFromEmail(string email)
    {
        var e = (email ?? "").Trim();
        var at = e.LastIndexOf('@');
        if (at < 0 || at == e.Length - 1)
            return "";
        var domain = e.Substring(at + 1).Trim().TrimEnd('.').ToLowerInvariant();
        if (domain.Length == 0 || !domain.Contains('.') || FreeMailDomains.Contains(domain))
            return "";
        return domain;
    }

    public static Contact FindContactByEmail(AppDatabase db, string email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return null;

        var e = email.Trim().ToLower();
        return TenantMatch.Contacts(db)
            .FirstOrDefault(c => c.Email != null && c.Email.ToLower() == e);
    }

    public static Activity AddInboundNoteOnMatch(AppDatabase db, InquiryIntakeGuard.ExistingMatch match, string content,
        string sourceLabel, AppUser fallbackOwner = null)
    {
        if (match == null || !match.Found)
            return null;

        var deal = match.Deal;
        var contact = match.Contact;
        var owner = deal?.Owner ?? contact?.Owner ?? fallbackOwner;
        if (owner == null)
        {
            App.Log.Warning($"AddInboundNoteOnMatch: matched {match.MatchedBy} but no owner could be resolved");
            return null;
        }

        var subjectName = deal?.Name
            ?? $"{contact?.Name} {contact?.Surname}".Trim();
        string name;
        using (Texts.For(deal?.Tenant ?? contact?.Tenant ?? TenantConfig.AmbientTenant(db)))
            name = Texts.Format(App.Translations.Inquiries.WebInquiry,
                string.IsNullOrWhiteSpace(sourceLabel) ? App.Translations.Inquiries.UnknownSource : sourceLabel,
                string.IsNullOrWhiteSpace(subjectName) ? "-" : subjectName);

        var activity = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Description = content ?? "",
            Type = ActivityType.Note,
            ActivityState = ActivityState.NEW,
            Deal = deal,
            Contact = contact,
            AssignedTo = owner,
            PlannedTo = DateTime.Now,
        });
        db.SaveChanges();
        if (deal != null)
            MeetingBookingUtils.NotifyInboundOnDormantDeal(db, activity, deal);
        return activity;
    }

    internal static (string FirstName, string Surname) SplitPersonName(string wholeName)
    {
        if (string.IsNullOrWhiteSpace(wholeName))
            return ("", "");

        var parts = wholeName.Trim().Split(new[] { ' ', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
            return (parts[0], "");

        return (parts[0], string.Join(" ", parts.Skip(1)));
    }

    private static readonly System.Text.RegularExpressions.Regex CompanySuffix =
        new System.Text.RegularExpressions.Regex(
            @"\b(s\.?\s?r\.?\s?o|a\.?\s?s|v\.?\s?o\.?\s?s|k\.?\s?s|z\.?\s?s|z\.?\s?ú|o\.?\s?p\.?\s?s|družstvo|státní podnik)\.?\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static bool LooksLikeCompany(string name)
        => !string.IsNullOrWhiteSpace(name) && CompanySuffix.IsMatch(name.Trim());

    internal static bool DealHasRealCompany(Deal deal)
        => deal?.Company != null && !deal.Company.Placeholder;

    public static bool NeedsCompanyForNext(AppDatabase db, Activity activity)
    {
        if (activity?.Deal == null)
            return false;

        var rule = activity.DefaultActivity?.ActivityRules?.FirstOrDefault(r => r.ActivityState == ActivityState.NEXT);
        if (rule == null || rule.MoveToNextStage == null || rule.MoveToNextStage == DealStage._0NONE || rule.MoveToNextStage == DealStage._9LOST)
            return false;

        if (!DealQualification.IsInquiry(activity.Deal) || DealSteps.IsStepOfAnotherProduct(activity, activity.Deal))
            return false;
        return !DealHasRealCompany(activity.Deal);
    }

    public static bool HasCompanyForNext(Activity activity)
        => activity != null
           && (activity.Company != null || ActivityUtils.NewCompanyOf(activity).Length > 0);

    public static bool ShowsNewCompanyField(AppDatabase db, Activity activity)
        => activity != null
           && activity.ActivityState == ActivityState.NEW
           && NeedsCompanyForNext(db, activity);

    internal static IEnumerable<DefaultActivity> EntryTemplatesOf(InquirySource s)
    {
        if (s == null)
            return Enumerable.Empty<DefaultActivity>();

        ICollection<DefaultActivity> list;
        try { list = s.DefaultActivities; }
        catch (NullReferenceException) { list = null; }
        if (list == null)
            return Enumerable.Empty<DefaultActivity>();

        var seen = new HashSet<Guid>();
        return list
            .Where(t => t != null && !t.Archived && seen.Add(t.Id))
            .ToList();
    }
}

public static class WebFormIntake
{

    public sealed class Submission
    {
        public string Name { get; set; } = "";
        public string ContactEmail { get; set; } = "";
        public string ContactPhone { get; set; } = "";
        public string CompanyName { get; set; } = "";
        public string CompanyICO { get; set; } = "";
        public string Question { get; set; } = "";
        public string ContactLang { get; set; } = "";
        public string Source { get; set; } = "";

        public string Honeypot { get; set; } = "";
        public long? ElapsedMs { get; set; }
        public string TurnstileToken { get; set; } = "";
    }

    public static WebhookIntake.Result Handle(AppDatabase db, Submission model)
    {

        using var language = Texts.For(TenantConfig.AmbientTenant(db));
        var decision = InquiryIntakeGuard.EvaluateInbound(db, new InquiryIntakeGuard.Candidate
        {
            Name = model.Name,
            Company = model.CompanyName,
            Email = model.ContactEmail,
            Phone = model.ContactPhone,
            Message = model.Question,
            Source = model.Source,
            Honeypot = model.Honeypot,
            ElapsedMs = model.ElapsedMs,
            TurnstileToken = model.TurnstileToken,
        });

        var placed = IntakePlacement.Place(db, new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Active,
            Origin = "Web form",
            SourceName = decision.CleanSource,
            Name = model.Name,
            Email = model.ContactEmail,
            Phone = model.ContactPhone,
            CompanyName = model.CompanyName,
            CompanyIco = model.CompanyICO,
            Message = model.Question,
            Guard = decision,
        });

        if (placed.Outcome == IntakePlacement.Outcome.Rejected)

            return WebhookIntake.Result.Done($"Rejected ({decision.Explain()}), nothing stored: {model.ContactEmail}");
        return WebhookIntake.Result.Done($"Inquiry intake: {placed.Describe()}");
    }
}

public static class InquirySpamGuard
{

    public const string SuspectSuffix = "-spam-suspect";
    public const int Threshold = 3;
    private const int ShapeCap = 2;

    public sealed class Verdict
    {
        public int Score { get; set; }
        public List<string> Reasons { get; set; } = new List<string>();

        public string Source { get; set; }
        public bool IsSpam => Score >= Threshold;
        public string Explain() => Reasons.Count == 0 ? "-" : string.Join(", ", Reasons);
    }

    public static Verdict Check(string name, string company, string email, string phone, string message, string source)
    {
        var verdict = new Verdict { Source = (source ?? "").Trim() };
        var content = 0;
        var shape = 0;

        if (verdict.Source.EndsWith(SuspectSuffix, StringComparison.OrdinalIgnoreCase))
        {
            verdict.Source = verdict.Source.Substring(0, verdict.Source.Length - SuspectSuffix.Length);
            content += 3;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamFlaggedByWebsite);
        }

        var text = (message ?? "").Trim();
        if (text.Length > 0 && !text.Any(char.IsLetter) && text.Count(char.IsDigit) >= 5)
        {
            content += 2;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamDigitsOnly);
        }
        else if (text.Length > 0 && !text.Any(char.IsWhiteSpace) && text.All(char.IsLetter) && text.Length >= 10
            && IsRandomWord(text))
        {
            content += 2;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamRandomMessage);
        }

        if (HasRandomWord(name))
        {
            content += 2;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamRandomName);
        }
        if (HasRandomWord(company))
        {
            content += 2;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamRandomCompany);
        }

        if (OneWordLlc.IsMatch(company ?? ""))
        {
            shape += 1;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamOneWordLlc);
        }
        var (dots, plus) = GmailAlias(email);
        if (dots >= 3)
        {
            shape += 2;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamGmailDots);
        }
        else if (dots == 2 || plus)
        {
            shape += 1;
            verdict.Reasons.Add(plus ? App.Translations.Inquiries.SpamGmailPlus : App.Translations.Inquiries.SpamGmailDots);
        }
        if (IsBareUsNumber(phone))
        {
            shape += 1;
            verdict.Reasons.Add(App.Translations.Inquiries.SpamUsNumber);
        }

        verdict.Score = content + Math.Min(shape, ShapeCap);
        return verdict;
    }

    private static readonly System.Text.RegularExpressions.Regex OneWordLlc =
        new System.Text.RegularExpressions.Regex(@"^\s*\S+\s+L\.?L\.?C\.?\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private const string Vowels = "aeiouyáéěíóúůýäëïöüÿàèìòùâêîôûãõåæøœ";

    private static readonly string[] Digraphs = { "sch", "ch", "ck", "ph", "th", "sh", "tz", "sz", "cz", "rz", "dz", "gh" };

    internal static bool HasRandomWord(string value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Any(IsRandomWord);

    internal static bool IsRandomWord(string word)
    {

        if (word.IndexOfAny(new[] { '.', '/', '@', ':' }) >= 0)
            return false;
        var letters = new string(word.Where(char.IsLetter).ToArray());
        if (letters.Length < 5 || letters.All(char.IsUpper))
            return false;

        var humps = 0;
        for (var i = 1; i < letters.Length; i++)
            if (char.IsUpper(letters[i]) && char.IsLower(letters[i - 1]))
                humps++;
        if (humps >= 3)
            return true;

        var folded = letters.ToLowerInvariant();
        foreach (var d in Digraphs)
            folded = folded.Replace(d, d.Substring(0, 1));

        if (!folded.Any(c => Vowels.IndexOf(c) >= 0))
            return true;

        var run = 0;
        var longest = 0;
        foreach (var c in folded)
        {
            run = Vowels.IndexOf(c) >= 0 ? 0 : run + 1;
            longest = Math.Max(longest, run);
        }
        return longest >= 6;
    }

    internal static (int Dots, bool Plus) GmailAlias(string email)
    {
        var value = (email ?? "").Trim().ToLowerInvariant();
        var at = value.LastIndexOf('@');
        if (at < 1)
            return (0, false);
        var domain = value.Substring(at + 1);
        if (domain != "gmail.com" && domain != "googlemail.com")
            return (0, false);
        var local = value.Substring(0, at);
        var plus = local.IndexOf('+');
        if (plus >= 0)
            local = local.Substring(0, plus);
        return (local.Count(c => c == '.'), plus >= 0);
    }

    internal static bool IsBareUsNumber(string phone)
    {
        var raw = (phone ?? "").Trim();
        if (raw.StartsWith("+") || raw.StartsWith("00"))
            return false;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        return digits.Length == 10 && digits[0] >= '2' && digits[0] <= '9';
    }
}
