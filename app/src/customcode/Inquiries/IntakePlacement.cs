namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class IntakePlacement
{

    public enum Channel
    {
        Active,
        Passive,
    }

    public enum Verdict
    {
        Accepted,

        Unreadable,

        Rejected,
    }

    public enum Outcome
    {

        Rejected,

        NewInquiry,

        LinkedInquiry,

        MessageOnDeal,

        ActivityOnDeal,

        ActivityOnContact,
    }

    public static class Reasons
    {
        public const string Antispam = "antispam";
        public const string Unreadable = "unreadable";
    }

    public sealed class Request
    {
        public Channel Channel = Channel.Active;

        public string Origin = "Intake";

        public Tenant Tenant;

        public InquirySource Source;
        public string SourceName = "";

        public string SourceDetail = "";

        public string Name = "";
        public string Email = "";
        public string Phone = "";

        public string CompanyName = "";
        public string CompanyIco = "";
        public string CompanyVat = "";
        public string CompanyWeb = "";

        public string Title = "";
        public string Subject = "";
        public string Message = "";

        public bool MessageNote = true;

        public InquiryIntakeGuard.Decision Guard;

        public string UnreadableReason = "";

        public AppUser Owner;

        public AppUser CurrentUser;

        public Product Product;

        public bool Notify = true;
        public bool EntrySteps = true;

        public bool CompleteFromRegistry = true;

        public DateTime? MeetingStart;
        public DateTime? MeetingEnd;
        public string CalendarUid = "";
        public string OnlineUrl = "";

        public IntakeResolver.Resolution Known;

        public Batch Batch;
    }

    public sealed class Batch
    {
        internal InquiryIdentityUtils.IdentityIndex Companies;

        public static Batch Start(AppDatabase db, Tenant tenant)
        {
            using var run = tenant != null ? TenantRun.Enter(tenant) : null;
            return new Batch { Companies = InquiryIdentityUtils.IdentityIndex.Load(db) };
        }
    }

    public sealed class Result
    {
        public Outcome Outcome;

        public string Reason = "";

        public string ReasonText = "";
        public Contact Contact;
        public bool ContactCreated;
        public Company Company;
        public bool CompanyCreated;

        public Deal Deal;
        public bool DealCreated;

        public Deal LinkedTo;

        public Activity Activity;
        public int EntrySteps;
        public bool Notified;
        public AppUser Owner;

        public string MatchedBy = "";

        public string Describe()
        {
            var parts = new List<string> { Outcome.ToString() };
            if (Reason.Length > 0) parts.Add($"reason {Reason}");
            if (MatchedBy.Length > 0) parts.Add($"known by {MatchedBy}");
            if (Deal != null) parts.Add((DealCreated ? "new deal " : "deal ") + $"'{Deal.Name}'");
            if (LinkedTo != null) parts.Add($"linked with '{LinkedTo.Name}'");
            if (ContactCreated) parts.Add("new contact");
            if (CompanyCreated) parts.Add("new company");
            if (EntrySteps > 0) parts.Add($"{EntrySteps} entry step(s)");
            if (Notified) parts.Add("owner notified");
            return string.Join(", ", parts);
        }
    }

    public sealed class Facts
    {
        public Channel Channel;
        public Verdict Verdict;

        public bool Known;
        public bool LiveDealSameProduct;
        public bool LiveDealOtherProduct;
    }

    public sealed class Decision
    {
        public Outcome Outcome;
        public string Reason = "";
    }

    private static Decision Is(Outcome outcome, string reason = "") => new Decision { Outcome = outcome, Reason = reason };

    public static Decision Decide(Facts f)
    {
        if (f == null)
            throw new ArgumentNullException(nameof(f));

        if (f.Verdict == Verdict.Rejected)
            return Is(Outcome.Rejected, Reasons.Antispam);
        if (f.Verdict == Verdict.Unreadable)
            return Is(Outcome.NewInquiry, Reasons.Unreadable);

        if (f.Channel == Channel.Passive)
        {
            if (!f.Known)
                return Is(Outcome.NewInquiry);
            return f.LiveDealSameProduct || f.LiveDealOtherProduct ? Is(Outcome.ActivityOnDeal) : Is(Outcome.ActivityOnContact);
        }

        if (f.LiveDealSameProduct)
            return Is(Outcome.MessageOnDeal);
        return f.LiveDealOtherProduct ? Is(Outcome.LinkedInquiry) : Is(Outcome.NewInquiry);
    }

    public static Verdict VerdictOf(InquiryIntakeGuard.Decision guard, string unreadableReason)
    {
        if (guard != null && guard.IsRejected)
            return Verdict.Rejected;
        return string.IsNullOrWhiteSpace(unreadableReason) ? Verdict.Accepted : Verdict.Unreadable;
    }

    public static bool SameProduct(Guid? dealProductRoot, Guid? inquiryProductRoot)
        => dealProductRoot == null || inquiryProductRoot == null || dealProductRoot == inquiryProductRoot;

    public static string NameOf(string company, string person, string title, string email, string phone)
        => new[] { company, person, title, email, phone }
            .Select(v => (v ?? "").Trim())
            .FirstOrDefault(v => v.Length > 0) ?? "";

    public static string DescriptionOf(string message)
    {
        var text = (message ?? "").Trim();
        if (text.Length == 0)
            return "";
        var encoded = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        return "<p>" + encoded.Replace("\r\n", "<br>").Replace("\n", "<br>") + "</p>";
    }

    internal static (string First, string Last) PersonOf(string wholeName)
    {
        var name = (wholeName ?? "").Trim();
        if (name.Length == 0 || InquiryUtils.LooksLikeCompany(name))
            return ("", "");
        return InquiryUtils.SplitPersonName(name);
    }

    public static Result Place(AppDatabase db, Request request)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (request == null)
            throw new ArgumentNullException(nameof(request));

        var tenant = request.Tenant ?? request.Source?.Tenant ?? TenantMatch.TenantOf(db);

        if (tenant == null)
            throw new BusinessException($"{request.Origin}: the inquiry names no company - it was not taken in.");
        using var run = TenantRun.Enter(tenant);

        using var language = Texts.For(tenant ?? TenantConfig.AmbientTenant(db));

        var verdict = VerdictOf(request.Guard, request.UnreadableReason);
        if (verdict == Verdict.Rejected)
        {
            var refused = Decide(new Facts { Channel = request.Channel, Verdict = verdict });
            var why = request.Guard.Explain();
            App.Log.Warning($"{request.Origin}: message from '{request.Source?.Name ?? Clean(request.SourceName)}' refused, nothing stored ({why}).");
            return new Result { Outcome = refused.Outcome, Reason = refused.Reason, ReasonText = why };
        }

        var active = request.Channel == Channel.Active;
        var source = request.Source
            ?? (active || !string.IsNullOrWhiteSpace(request.SourceName) ? UserUtils.GetOrCreateInquirySource(db, request.SourceName) : null);
        if (source != null && !DealQualification.SameTenant(tenant, source.Tenant))
            throw new BusinessException($"{request.Origin}: the inquiry source '{source.Name}' belongs to another company.");

        var resolution = request.Known
            ?? (request.Batch != null
                ? new IntakeResolver.Resolution()
                : IntakeResolver.Resolve(db, tenant, request.Email, request.Phone));

        var product = request.Product ?? source?.Product;
        var productRoot = ProductFamilyUtils.Root(product)?.Id;
        var live = resolution.LiveDeals ?? new List<Deal>();
        var sameProduct = live.Where(d => SameProduct(ProductFamilyUtils.Root(d.Product)?.Id, productRoot)).ToList();

        var known = resolution.Known || live.Count > 0;
        var creates = verdict == Verdict.Unreadable || (active ? sameProduct.Count == 0 : !known);
        var owner = request.Owner ?? source?.DefaultUser;
        if (owner == null && creates)
            owner = UserUtils.ResolveDealOwner(db, current: request.CurrentUser);

        var (first, last) = PersonOf(request.Name);
        var facts = new InquiryIdentityUtils.IdentityFacts
        {
            FirstName = first,
            Surname = last,
            Email = Clean(request.Email),
            Phone = Clean(request.Phone),
            CompanyName = Clean(request.CompanyName),
            CompanyIco = InquiryIdentityUtils.Digits(request.CompanyIco),
            CompanyVat = Clean(request.CompanyVat).Replace(" ", ""),
            CompanyWeb = Clean(request.CompanyWeb),
        };

        var decision = Decide(new Facts
        {
            Channel = request.Channel,
            Verdict = verdict,
            Known = known,
            LiveDealSameProduct = sameProduct.Count > 0,
            LiveDealOtherProduct = live.Count > sameProduct.Count,
        });

        var result = new Result
        {
            Outcome = decision.Outcome,
            Reason = decision.Reason,
            Contact = resolution.Contact,
            MatchedBy = resolution.MatchedBy ?? "",
            Owner = owner,
        };
        var state = new Run
        {
            Db = db,
            Request = request,
            Tenant = tenant,
            Source = source,
            Product = product,
            Owner = owner,
            Facts = facts,
            Resolution = resolution,
        };

        switch (decision.Outcome)
        {
            case Outcome.MessageOnDeal:
                MessageOnDeal(state, result, sameProduct);
                break;
            case Outcome.NewInquiry:
                NewInquiry(state, result, null);
                break;
            case Outcome.LinkedInquiry:
                NewInquiry(state, result, Choose(state, live));
                break;
            case Outcome.ActivityOnDeal:
                result.Deal = Choose(state, live);
                result.Company = result.Deal?.Company ?? resolution.Contact?.Company;
                break;
            case Outcome.ActivityOnContact:
                result.Company = resolution.Contact?.Company;
                break;
        }

        App.Log.Info($"{request.Origin}: intake from '{source?.Name ?? "-"}' ({request.Channel}): {result.Describe()}.");
        return result;
    }

    private sealed class Run
    {
        public AppDatabase Db;
        public Request Request;
        public Tenant Tenant;
        public InquirySource Source;
        public Product Product;
        public AppUser Owner;
        public InquiryIdentityUtils.IdentityFacts Facts;
        public IntakeResolver.Resolution Resolution;
    }

    private static string Clean(string value) => (value ?? "").Trim();

    private static string SourceLabel(Run s) => s.Source?.Name ?? Clean(s.Request.SourceName);

    private static Deal Choose(Run s, List<Deal> candidates)
        => DealChooser.Choose(s.Db, candidates, candidates.FirstOrDefault(), new DealChooser.Message
        {
            Kind = "incoming inquiry",
            Subject = Clean(s.Request.Subject),
            Text = Clean(s.Request.Message),
            Product = s.Product,
            Recipient = s.Owner,
            Origin = s.Request.Origin,
        });

    private static void MessageOnDeal(Run s, Result result, List<Deal> sameProduct)
    {
        var db = s.Db;
        var deal = Choose(s, sameProduct);
        var contact = s.Resolution.Contact;

        var facts = s.Facts;
        var identityEmail = IdentityEmail(facts.Email, s.Resolution.MatchedBy, contact, deal.Contact, facts.FirstName, facts.Surname);
        if (!string.Equals(identityEmail, facts.Email, StringComparison.Ordinal))
            facts = WithEmail(facts, identityEmail);
        var report = InquiryIdentityUtils.ApplyIdentity(db, deal, facts, deal.Owner ?? s.Owner,
            registryByName: false, registry: s.Request.CompleteFromRegistry, known: contact);
        Stamp(s, report);
        if (report.Changed)
            db.SaveChanges();

        result.Deal = deal;
        result.Contact = report.Contact ?? contact;
        result.ContactCreated = report.ContactCreated;
        result.Company = deal.Company ?? report.Company;
        result.CompanyCreated = report.CompanyCreated;
        result.Owner = deal.Owner ?? s.Owner;
        if (!s.Request.MessageNote)
            return;
        var message = Paragraphs(s.Request.Message, Unplaced(s.Facts, result.Contact, result.Company));
        result.Activity = InquiryUtils.AddInboundNoteOnMatch(db,
            new InquiryIntakeGuard.ExistingMatch { Contact = result.Contact, Deal = deal, MatchedBy = s.Resolution.MatchedBy },
            message, SourceLabel(s), s.Owner);
        if (result.Activity == null && message.Length > 0)
        {

            deal.Description = (deal.Description ?? "") + DescriptionOf(message);
            db.SaveChanges();
        }
    }

    private static string Paragraphs(params string[] parts)
        => string.Join("\n\n", parts.Select(Clean).Where(p => p.Length > 0));

    internal static string Unplaced(InquiryIdentityUtils.IdentityFacts facts, Contact contact, Company company)
    {
        if (facts == null)
            return "";
        var left = new List<string>();

        var name = Clean($"{Clean(facts.FirstName)} {Clean(facts.Surname)}");
        var known = Clean($"{Clean(contact?.Name)} {Clean(contact?.Surname)}");
        if (!string.Equals(name, known, StringComparison.OrdinalIgnoreCase))
            left.Add(name);
        if (IntakeResolver.EmailKey(facts.Email) != IntakeResolver.EmailKey(contact?.Email))
            left.Add(Clean(facts.Email));
        if (contact == null || IntakeResolver.PhoneKey(facts.Phone) != IntakeResolver.PhoneKey(contact?.Phone))
            left.Add(Clean(facts.Phone));

        string CompanyKey(string value) => InquiryIdentityUtils.WithoutLegalForm(InquiryIdentityUtils.NormalizeCompanyName(value));
        if (CompanyKey(facts.CompanyName) != CompanyKey(company?.Name))
            left.Add(Clean(facts.CompanyName));
        if (InquiryIdentityUtils.Digits(facts.CompanyIco) != InquiryIdentityUtils.Digits(company?.ICO))
            left.Add(Clean(facts.CompanyIco));
        if (company == null)
        {
            left.Add(Clean(facts.CompanyVat));

            if (!string.Equals(Clean(facts.CompanyWeb), InquiryUtils.CompanyWebFromEmail(facts.Email), StringComparison.OrdinalIgnoreCase))
                left.Add(Clean(facts.CompanyWeb));
        }
        return string.Join(", ", left.Where(v => v.Length > 0));
    }

    internal static string IdentityEmail(string typed, string matchedBy, Contact known, Contact main, string firstName, string surname)
    {
        var typedEmail = typed ?? "";
        if (matchedBy != "phone" || known == null || main == null)
            return typedEmail;
        if (!ReferenceEquals(known, main) && (known.Id == Guid.Empty || known.Id != main.Id))
            return typedEmail;
        var own = (known.Email ?? "").Trim();
        if (own.Length == 0)
            return typedEmail;
        var typedName = $"{(firstName ?? "").Trim()} {(surname ?? "").Trim()}".Trim();
        var knownName = $"{(known.Name ?? "").Trim()} {(known.Surname ?? "").Trim()}".Trim();
        if (typedName.Length > 0 && knownName.Length > 0 && !string.Equals(typedName, knownName, StringComparison.OrdinalIgnoreCase))
            return typedEmail;
        return own;
    }

    private static InquiryIdentityUtils.IdentityFacts WithEmail(InquiryIdentityUtils.IdentityFacts facts, string email)
        => new InquiryIdentityUtils.IdentityFacts
        {
            FirstName = facts.FirstName,
            Surname = facts.Surname,
            Role = facts.Role,
            Email = email,
            Phone = facts.Phone,
            CompanyName = facts.CompanyName,
            CompanyIco = facts.CompanyIco,
            CompanyVat = facts.CompanyVat,
            CompanyWeb = facts.CompanyWeb,
            CompanyCity = facts.CompanyCity,
            Quote = facts.Quote,
        };

    private static void Stamp(Run s, InquiryIdentityUtils.IdentityReport report)
    {
        if (s.Tenant == null || report == null)
            return;
        if (report.CompanyCreated && report.Company != null && report.Company.Tenant == null)
            report.Company.Tenant = s.Tenant;
        if (report.ContactCreated && report.Contact != null && report.Contact.Tenant == null)
            report.Contact.Tenant = s.Tenant;
    }

    private static void NewInquiry(Run s, Result result, Deal linkTo)
    {
        var db = s.Db;
        var request = s.Request;
        var known = s.Resolution.Contact;

        var report = InquiryIdentityUtils.ApplyIdentity(db, null, s.Facts, s.Owner,
            registryByName: false, registry: request.CompleteFromRegistry, index: request.Batch?.Companies,
            known: known, product: s.Product);
        Stamp(s, report);
        var contact = report.Contact ?? known;
        var company = report.Company ?? contact?.Company;
        db.SaveChanges();

        if (result.Reason == Reasons.Unreadable)
            result.ReasonText = Clean(request.UnreadableReason);
        var name = NameOf(company != null && !company.Placeholder ? company.Name : request.CompanyName,
            request.Name, request.Title, request.Email, request.Phone);
        var deal = db.DealSet.Add(new Deal
        {
            Name = name.Length > 0 ? name : App.Translations.Intake.InquiryFallbackName,
            Contact = contact,
            Company = company,
            Owner = s.Owner,
            Product = s.Product,
            InquirySource = s.Source,
            SourceDetail = Clean(request.SourceDetail),
            Description = DescriptionOf(Paragraphs(result.ReasonText, Unplaced(s.Facts, contact, company), request.Message)),
            Tenant = s.Tenant,
        });
        db.SaveChanges();
        if (s.Owner == null)
            App.Log.Warning($"{request.Origin}: nobody could be made the owner of the inquiry '{deal.Name}' ({deal.Id}), it is saved without one.");

        if (linkTo != null && DealLinks.Link(deal, linkTo))
        {
            result.LinkedTo = linkTo;
            db.SaveChanges();
        }

        result.Deal = deal;
        result.DealCreated = true;
        result.Contact = contact;
        result.ContactCreated = report.ContactCreated;
        result.Company = company;
        result.CompanyCreated = report.CompanyCreated;

        if (request.Channel == Channel.Passive)
            return;
        if (request.EntrySteps)
        {
            try
            {
                result.EntrySteps = DealUtils.StartInquiry(db, deal, request.MeetingStart, request.MeetingEnd,
                    request.CalendarUid, request.OnlineUrl);
            }
            catch (Exception ex)
            {
                App.Log.Error($"{request.Origin}: the entry steps of the inquiry '{deal.Name}' could not be created", ex);
            }
        }
        if (request.Notify)
            result.Notified = NotifyOwner(db, deal, s.Source);
    }

    private static bool NotifyOwner(AppDatabase db, Deal deal, InquirySource source)
    {
        if (source != null && !source.NotifyOwner)
            return false;

        var owner = deal.Owner;
        if (owner == null || string.IsNullOrWhiteSpace(owner.Email))
        {
            App.Log.Info($"IntakePlacement: the owner of the inquiry '{deal.Name}' has no e-mail address, no notification sent.");
            return false;
        }

        try
        {
            var model = new TemplateObject.MainNotifyModel
            {
                Title = App.Translations.Intake.NewInquiryTitle,
                Message = Texts.Format(App.Translations.Intake.NewInquiryMessage,
                    string.IsNullOrWhiteSpace(source?.Name) ? App.Translations.Intake.UnknownSource : source.Name),
                Content = AppTemplates.Notify.NewDeal.Render(deal),
                Link = $"{App.Urls.Pages.Deal_detail.Generate(deal)}",
            };
            MailQueueUtils.EnqueueNotification(db, owner.Email,
                Texts.Format(App.Translations.Intake.NewInquirySubject, deal.Name), AppTemplates.Notify.Main.Render(model));
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Error($"IntakePlacement: the notification of the inquiry '{deal.Name}' for {owner.Email} could not be queued", ex);
            return false;
        }
    }
}
