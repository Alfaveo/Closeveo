namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public static class DealImportUtils
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public sealed class Result
    {
        public int Deals, Appended, Activities, EvidenceActivities, Documents, Skipped;

        public int ClosedDocumentSteps;
        public List<string> Notes = new();
        public string Summary => Texts.Format(App.Translations.ExportImport.DimpSummary, Deals, Appended, Activities, EvidenceActivities, Documents, Skipped);
    }

    public static DealExportDto Deserialize(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml) || System.Text.Encoding.UTF8.GetByteCount(yaml) > MaxBytes)
            throw new FormatException(App.Translations.ExportImport.Dimp1);
        DealExportDto data;
        try
        {

            var stream = new YamlDotNet.RepresentationModel.YamlStream();
            stream.Load(new System.IO.StringReader(yaml));
            if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlDotNet.RepresentationModel.YamlMappingNode root)
                throw new FormatException(App.Translations.ExportImport.Dimp2);
            root.Children.Remove(new YamlDotNet.RepresentationModel.YamlScalarNode("exportedAt"));
            using var normalized = new System.IO.StringWriter();
            stream.Save(normalized, false);
            data = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithDuplicateKeyChecking().Build().Deserialize<DealExportDto>(normalized.ToString());
        }
        catch (YamlDotNet.Core.YamlException ex)
        { throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp3, ex.Message), ex); }
        Validate(data);
        return data;
    }

    public static void Validate(DealExportDto data)
    {
        if (data?.Deals == null || data.Deals.Count == 0 || data.Deals.Count > 100)
            throw new FormatException(App.Translations.ExportImport.Dimp4);
        var numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in data.Deals)
        {
            if (d == null || !Has(d.DealNumber) || !Has(d.Name) || !Has(d.Company) || !Has(d.Product))
                throw new FormatException(App.Translations.ExportImport.Dimp5);
            if (!numbers.Add(d.DealNumber.Trim())) throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp6, d.DealNumber));
            if (!DealStage.AllEntries.Any(s => s.Code == d.Stage)) throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp7, d.DealNumber, d.Stage));
            d.Activities ??= new(); d.Documents ??= new(); d.DealItems ??= new();
            if (d.Activities.Count > 1000 || d.Documents.Count > 100 || d.DealItems.Count > 1000)
                throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp8, d.DealNumber));
            foreach (var a in d.Activities)
            {
                if (a == null || !Has(a.Name) || !ActivityType.AllEntries.Any(t => t.Code == a.Type)
                    || !ActivityState.AllEntries.Any(s => s.Code == a.State))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp9, d.DealNumber));
                if (Has(a.DealStageAtCreation) && !DealStage.AllEntries.Any(s => s.Code == a.DealStageAtCreation))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp10, d.DealNumber, a.Name));
                if (a.PlannedTo.HasValue && a.PlannedEnd < a.PlannedTo)
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp11, d.DealNumber, a.Name));
                if (Has(a.StepVisibility) && !StepVisibility.AllEntries.Any(v => v.Code == a.StepVisibility))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp12, d.DealNumber, a.Name));
                if (Has(a.EvidenceKind) && a.EvidenceKind != "CAPTURE" && a.EvidenceKind != "ASSESSMENT")
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp13, d.DealNumber, a.Name));
            }
            var keyed = d.Activities.Where(a => Has(a.Key)).ToList();
            if (keyed.Select(a => a.Key).Distinct().Count() != keyed.Count)
                throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp14, d.DealNumber));
            foreach (var a in d.Activities)
            {
                var seen = new HashSet<ActivityDto>();
                var current = a;
                while (Has(current.PreviousActivityKey))
                {
                    if (!seen.Add(current)) throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp15, d.DealNumber));
                    current = keyed.SingleOrDefault(x => x.Key == current.PreviousActivityKey)
                        ?? throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp16, d.DealNumber, a.Name));
                }
            }
            foreach (var i in d.DealItems)
                if (i == null || !Has(i.Name) || !PriceItemType.AllEntries.Any(t => t.Code == i.PriceItemType)
                    || i.Count < 0 || (i.PriceItemType == "BAND" && i.From > i.To))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp17, d.DealNumber));
            var documentNumbers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var doc in d.Documents)
            {
                if (doc == null) throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp18, d.DealNumber));
                if (Has(doc.DocumentNumber) && !documentNumbers.Add(doc.DocumentNumber))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp19, d.DealNumber, doc.DocumentNumber));
                if (Has(doc.Activity) && d.Activities.Count(a => a.Name == doc.Activity) != 1)
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp20, d.DealNumber, doc.Activity));
            }
            foreach (var a in d.Activities.Where(a => Has(a.DocumentNumber)))
                if (!documentNumbers.Contains(a.DocumentNumber))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp21, d.DealNumber, a.Name, a.DocumentNumber));
        }
    }

    internal static bool IsOpenDocumentStep(DealDto deal, ActivityDto activity, bool templateIsDocumentStep)
    {
        if (activity == null || activity.Type != ActivityType.Document.Code || Has(activity.EvidenceKind))
            return false;
        if (activity.State != ActivityState.NEW.Code && activity.State != ActivityState.AI.Code && activity.State != ActivityState.STAY.Code)
            return false;
        return templateIsDocumentStep || Has(activity.DocumentNumber)
            || (deal?.Documents ?? new List<DocumentDto>()).Any(doc => doc != null && Has(doc.Activity) && doc.Activity == activity.Name);
    }

    private sealed class Plan
    {
        public DealDto Source;
        public Product Product;
        public PriceTier Tier;
        public AppUser Owner;
        public Company Company;
        public Contact Contact;
        public Deal Deal;

        public bool Append;
    }

    public static Result Run(AppDatabase db, string yaml, AppUser fallbackOwner, bool dryRun)
    {
        var data = Deserialize(yaml);
        var result = new Result();
        var products = db.ProductSet.ToList();

        var defaultActivities = db.DefaultActivitySet.ToList();
        var tiers = db.PriceTierSet.ToList();

        var users = TenantMatch.Users(db).ToList();
        var companies = TenantMatch.Companies(db).ToList();
        var contacts = TenantMatch.Contacts(db).ToList();
        var existing = TenantMatch.Deals(db).ToList();
        var plans = new List<Plan>();

        bool ClosesAsDocumentStep(DealDto d, ActivityDto a)
        {
            var named = Has(a.DefaultActivityName) ? defaultActivities.Where(t => t.Name == a.DefaultActivityName).Take(2).ToList() : new List<DefaultActivity>();
            return IsOpenDocumentStep(d, a, named.Count == 1 && StepRunner.IsDocumentStep(named[0]));
        }
        Product ProductOf(string name) => Unique(products.Where(p => p.Name == name), $"product '{name}'", true);
        PriceTier TierOf(string name, Product product) => !Has(name) ? null
            : Unique(tiers.Where(t => t.Name == name && t.Product?.Id == product.Id), $"price tier '{name}' of product '{product.Name}'", true);
        AppUser UserOf(string name)
        {
            var user = !Has(name) ? null : Unique(users.Where(u => u.Name == name), $"user '{name}'", false);
            if (user != null) return user;
            if (fallbackOwner == null || !users.Any(u => u.Id == fallbackOwner.Id))
                throw new FormatException(App.Translations.ExportImport.Dimp22);
            if (Has(name)) result.Notes.Add(Texts.Format(App.Translations.ExportImport.DimpUserNotFound, name, fallbackOwner.Name));
            return fallbackOwner;
        }

        Plan PlanAppend(DealDto d, List<Deal> sameNumber)
        {
            if (sameNumber.Count != 1)
                throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp23, d.DealNumber, sameNumber.Count));
            if (d.Documents.Any(o => !Has(o.DocumentNumber)))
                throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp24, d.DealNumber));
            foreach (var number in d.Documents.Select(o => o.DocumentNumber.Trim()))
                if (db.GeneratedDocumentSet.Any(o => o.DocumentNumber == number))
                    throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp25, d.DealNumber, number));
            var deal = sameNumber[0];
            var product = deal.Product ?? ProductOf(d.Product);
            foreach (var a in d.Activities)
            { var ap = Has(a.QualifiedProduct) ? ProductOf(a.QualifiedProduct) : product; TierOf(a.PriceTier, ap); UserOf(a.AssignedTo); }
            foreach (var doc in d.Documents) if (Has(doc.Product)) ProductOf(doc.Product);
            if (d.DealItems.Count > 0)
                result.Notes.Add($"{d.DealNumber}: appendToExisting leaves the deal's price items alone; the {d.DealItems.Count} item(s) in the file are ignored.");
            return new Plan { Source = d, Product = product, Owner = deal.Owner ?? UserOf(d.Owner), Company = deal.Company, Contact = deal.Contact, Deal = deal, Append = true };
        }
        foreach (var d in data.Deals)
        {
            var sameNumber = existing.Where(e => string.Equals(e.DealNumber?.Trim(), d.DealNumber.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameNumber.Count > 0 && d.AppendToExisting != true)
            { result.Skipped++; continue; }
            if (d.AppendToExisting == true)
            {
                plans.Add(PlanAppend(d, sameNumber));
                continue;
            }
            var product = ProductOf(d.Product);
            if (Has(d.Currency) && d.Currency != ProductSettings.CurrencyCode(product))
                throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp26, d.DealNumber, d.Currency));
            var company = Unique(companies.Where(c => c.Name == d.Company), $"company '{d.Company}'", false);
            var contact = company == null ? null : Unique(contacts.Where(c => c.Company?.Id == company.Id &&
                (Has(d.ContactEmail) ? string.Equals(c.Email, d.ContactEmail, StringComparison.OrdinalIgnoreCase)
                    : Has(d.Contact) && (c.Name + " " + c.Surname).Trim() == d.Contact)), $"contact '{d.Contact}'", false);
            plans.Add(new Plan { Source = d, Product = product, Tier = TierOf(d.PriceTier, product), Owner = UserOf(d.Owner), Company = company, Contact = contact });
            foreach (var a in d.Activities)
            { var ap = Has(a.QualifiedProduct) ? ProductOf(a.QualifiedProduct) : product; TierOf(a.PriceTier, ap); UserOf(a.AssignedTo); }
            foreach (var doc in d.Documents) if (Has(doc.Product)) ProductOf(doc.Product);
            foreach (var i in d.DealItems) TierOf(i.PriceTier, product);
        }

        foreach (var p in plans.Where(p => !p.Append && Has(p.Source.CreatedFromDeal)))
        {
            var reference = p.Source.CreatedFromDeal;
            var matches = existing.Count(d => d.DealNumber == reference || d.Name == reference)
                + plans.Count(d => !d.Append && (d.Source.DealNumber == reference || d.Source.Name == reference));
            if (matches != 1 || reference == p.Source.DealNumber || reference == p.Source.Name)
                throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp27, p.Source.DealNumber, reference));
        }
        result.Deals = plans.Count(p => !p.Append);
        result.Appended = plans.Count(p => p.Append);
        result.Activities = plans.Sum(p => p.Source.Activities.Count);
        result.EvidenceActivities = plans.Sum(p => p.Source.Activities.Sum(a =>
            Has(a.Assesment) && !p.Source.Activities.Any(child => Has(a.Key) && child.PreviousActivityKey == a.Key && child.EvidenceKind == "ASSESSMENT") ? 1 : 0));
        result.Documents = plans.Sum(p => p.Source.Documents.Count);
        result.Notes.AddRange(plans.Select(p => p.Append
            ? Texts.Format(App.Translations.ExportImport.DimpAppended, p.Deal.DealNumber, p.Deal.Name, p.Source.Activities.Count, p.Source.Documents.Count, string.Join(", ", p.Source.Documents.Select(o => o.DocumentNumber)))
            : Texts.Format(App.Translations.ExportImport.DimpDeal, p.Source.DealNumber, p.Source.Name)));
        result.Notes.Add(App.Translations.ExportImport.DimpSnapshotNote);
        if (plans.Any(p => p.Source.Activities.Any(a => Has(a.DefaultActivityName) && !Has(a.Key))))
            result.Notes.Add(App.Translations.ExportImport.DimpOlderExport);
        if (plans.Any(p => p.Source.Activities.Any(a => a.EvidenceKind == "CAPTURE")))
            result.Notes.Add(App.Translations.ExportImport.DimpEvidenceEra);
        result.ClosedDocumentSteps = plans.Sum(p => p.Source.Activities.Count(a => a.EvidenceKind != "CAPTURE" && ClosesAsDocumentStep(p.Source, a)));
        if (result.ClosedDocumentSteps > 0)
            result.Notes.Add(Texts.Format(App.Translations.ExportImport.DimpDocumentStepsClosed, result.ClosedDocumentSteps));
        if (dryRun || plans.Count == 0) return result;

        foreach (var p in plans.Where(p => !p.Append))
        {
            var d = p.Source;
            p.Company ??= companies.FirstOrDefault(c => c.Name == d.Company);
            if (p.Company == null)
            {
                p.Company = db.CompanySet.Add(new Company { Name = d.Company, DateCreated = Date(d.DateCreated) });
                companies.Add(p.Company);
            }
            if (p.Contact == null && (Has(d.Contact) || Has(d.ContactEmail)))
            {
                p.Contact = contacts.FirstOrDefault(c => c.Company?.Id == p.Company.Id &&
                    (Has(d.ContactEmail) ? string.Equals(c.Email, d.ContactEmail, StringComparison.OrdinalIgnoreCase)
                        : (c.Name + " " + c.Surname).Trim() == d.Contact));
                if (p.Contact == null)
                {
                    p.Contact = db.ContactSet.Add(new Contact
                    {
                        Name = d.Contact ?? d.ContactEmail,
                        Email = d.ContactEmail ?? "",
                        Company = p.Company,
                        Owner = p.Owner,
                        DateCreated = Date(d.DateCreated)
                    });
                    contacts.Add(p.Contact);
                }
            }
            p.Deal = AddInState(e => db.DealSet.Add(e), new Deal(), DealStage.AllEntries.Single(s => s.Code == d.Stage), item =>
            {
                item.Name = d.Name; item.DealNumber = d.DealNumber.Trim(); item.Owner = p.Owner;
                item.Company = p.Company; item.Contact = p.Contact; item.Product = p.Product; item.PriceTier = p.Tier;
                item.Value = d.Value; item.Probability = d.Probability;
                item.Description = TextHtml(d.Description); item.DateCreated = Date(d.DateCreated);
                item.ExpectedClosure = d.ExpectedClosure ?? ""; item.ReasonForLossOrWin = d.ReasonForLossOrWin ?? "";

                item.QualifiedAt = DealQualification.AtCreation(d.Stage, item.DateCreated, DateTime.Now);
            });

            foreach (var dc in d.Contacts ?? new List<DealContactDto>())
            {
                if (!Has(dc.Name) && !Has(dc.Email)) continue;
                var other = contacts.FirstOrDefault(c => c.Company?.Id == p.Company.Id &&
                    (Has(dc.Email) ? string.Equals(c.Email, dc.Email, StringComparison.OrdinalIgnoreCase)
                        : (c.Name + " " + c.Surname).Trim() == dc.Name));
                if (other == null)
                {
                    var parts = (dc.Name ?? dc.Email).Trim().Split(' ', 2);
                    other = db.ContactSet.Add(new Contact
                    {
                        Name = parts[0],
                        Surname = parts.Length > 1 ? parts[1] : "",
                        Email = dc.Email ?? "",
                        Phone = dc.Phone ?? "",
                        Role = dc.Role ?? "",
                        Company = p.Company,
                        Owner = p.Owner,
                        DateCreated = Date(d.DateCreated)
                    });
                    contacts.Add(other);
                }
                if (p.Contact == null || other.Id != p.Contact.Id)
                    p.Deal.Contacts.Add(other);
            }
        }
        DefaultActivity assessment = null;

        DefaultActivity AssessmentTemplate() => db.DefaultActivitySet.Add(new DefaultActivity
        {
            Name = "Snapshot import · assessment · " + Guid.NewGuid().ToString("N")[..8],
            Type = ActivityType.Task,
            StepVisibility = StepVisibility.SYSTEM,
            DefaultActivityState = ActivityState.CLOSE,
            StepOperation = StepOperation.AI_ASSESSMENT,
            StepInputSource = StepInputSource.PREVIOUS_OUTPUT,
            AutoComplete = false,
            Archived = true
        });
        foreach (var p in plans)
        {
            var d = p.Source;
            if (!p.Append && Has(d.CreatedFromDeal)) p.Deal.CreatedFromDeal = existing.Concat(plans.Where(x => !x.Append).Select(x => x.Deal))
                .Single(x => x.DealNumber == d.CreatedFromDeal || x.Name == d.CreatedFromDeal);
            foreach (var i in p.Append ? new List<DealItemDto>() : d.DealItems)
            {
                var item = db.DealItemSet.Add(new DealItem
                {
                    Name = i.Name,
                    Deal = p.Deal,
                    Price = i.Price,
                    Count = i.Count ?? 0,
                    From = i.From ?? 0,
                    To = i.To ?? 0,
                    Recurring = i.Recurring,
                    Description = i.Description ?? "",
                    PriceItemType = PriceItemType.AllEntries.Single(t => t.Code == i.PriceItemType),
                    PriceTier = TierOf(i.PriceTier, p.Product),
                    Optional = i.Optional,
                });
            }
            var acts = new List<(ActivityDto Source, Activity Entity)>();

            var droppedParent = d.Activities
                .Where(a => a.EvidenceKind == "CAPTURE" && Has(a.Key))
                .ToDictionary(a => a.Key, a => a.PreviousActivityKey);
            string ParentKeyOf(string key)
            {
                for (var hops = 0; Has(key) && droppedParent.ContainsKey(key) && hops < 32; hops++)
                    key = droppedParent[key];
                return key;
            }

            foreach (var a in d.Activities.Where(x => x.EvidenceKind == "CAPTURE"))
            {
                var parent = d.Activities.FirstOrDefault(x => Has(a.PreviousActivityKey) && x.Key == a.PreviousActivityKey);
                if (parent != null && !Has(parent.AudioTranscript) && Has(a.ActivitySummary))
                    parent.AudioTranscript = a.ActivitySummary;
            }

            foreach (var a in d.Activities.Where(x => x.EvidenceKind != "CAPTURE"))
            {
                var ap = Has(a.QualifiedProduct) ? ProductOf(a.QualifiedProduct) : p.Product;

                DefaultActivity template = null;
                if (Has(a.DefaultActivityName))
                {
                    template = Unique(defaultActivities.Where(t => t.Name == a.DefaultActivityName),
                        $"activity template '{a.DefaultActivityName}'", false);
                    if (template == null)
                        result.Notes.Add(Texts.Format(App.Translations.ExportImport.DimpNoTemplate, a.DefaultActivityName, a.Name));
                }

                var snapshotState = Has(a.EvidenceKind) ? ActivityState.CLOSE : ActivityState.AllEntries.Single(s => s.Code == a.State);

                if (snapshotState == ActivityState.AI)
                    snapshotState = ActivityState.NEW;

                if (ClosesAsDocumentStep(d, a))
                    snapshotState = ActivityState.CLOSE;
                var activity = AddInState(e => db.ActivitySet.Add(e), new Activity(), snapshotState, item =>
                {
                    item.Name = a.Name; item.Deal = p.Deal; item.Company = p.Company; item.Contact = p.Contact;
                    item.AssignedTo = UserOf(a.AssignedTo); item.Product = ap; item.PriceTier = TierOf(a.PriceTier, ap);
                    item.Type = ActivityType.AllEntries.Single(t => t.Code == a.Type);
                    item.StepVisibility = Has(a.StepVisibility) ? StepVisibility.AllEntries.Single(v => v.Code == a.StepVisibility) : StepVisibility.BUSINESS;
                    item.DealStage = DealStage.AllEntries.Single(s => s.Code == (Has(a.DealStageAtCreation) ? a.DealStageAtCreation : d.Stage));
                    item.DateCreated = Date(a.DateCreated); item.PlannedTo = a.PlannedTo; item.PlannedEnd = a.PlannedEnd; item.Duration = a.Duration;

                    var fromTemplate = template != null && snapshotState == ActivityState.NEW && Has(template.Description);
                    item.Description = fromTemplate ? template.Description : TextHtml(a.Description ?? a.ActivitySummary);

                    if (fromTemplate)
                        ActivityEvidence.SetDescriptionBaseline(item, item.Description);
                    item.ActivitySummary = TextHtml(a.ActivitySummary);

                    item.AudioTranscript = TextHtml(a.AudioTranscript);
                    item.ApiPayload = a.ApiPayload ?? "";

                    item.EmailSentAt = a.EmailSentAt ?? (a.EmailSent ? Date(a.DateCreated) : (DateTime?)null);
                    item.ErrorMessage = a.ErrorMessage ?? "";

                    item.ConfigStamp = a.ConfigStamp ?? "";

                    item.DefaultActivity = template;
                });
                acts.Add((a, activity));

                if (a.EvidenceKind == "ASSESSMENT") activity.DefaultActivity = assessment ??= AssessmentTemplate();
                if (Has(a.Assesment) && !(Has(a.Key) && d.Activities.Any(child => child.PreviousActivityKey == a.Key
                        && child.EvidenceKind == "ASSESSMENT")))
                {
                    AddInState(e => db.ActivitySet.Add(e), new Activity(), ActivityState.CLOSE, item =>
                    {
                        item.Name = App.Translations.ExportImport.DimpImportedAssessment;
                        item.Deal = p.Deal; item.Company = p.Company; item.Contact = p.Contact; item.Product = ap; item.AssignedTo = activity.AssignedTo;
                        item.PreviousActivity = activity; item.DefaultActivity = assessment ??= AssessmentTemplate(); item.Type = ActivityType.Task;
                        item.StepVisibility = StepVisibility.SYSTEM;
                        item.DealStage = activity.DealStage; item.DateCreated = activity.DateCreated; item.ActivitySummary = TextHtml(a.Assesment);
                    });
                }
            }
            foreach (var a in acts.Where(a => Has(ParentKeyOf(a.Source.PreviousActivityKey))))
            {
                var parentKey = ParentKeyOf(a.Source.PreviousActivityKey);
                a.Entity.PreviousActivity = acts.Single(previous => previous.Source.Key == parentKey).Entity;
            }
            var docs = new Dictionary<string, GeneratedDocument>();
            foreach (var doc in d.Documents)
            {

                var status = doc.SignatureDate.HasValue ? DocumentStatus.SIGNED
                    : DocumentStatus.AllEntries.FirstOrDefault(x => x.Code == doc.Status) ?? DocumentStatus.CONFIRMED;

                var entity = AddInState(e => db.GeneratedDocumentSet.Add(e), new GeneratedDocument(), status, item =>
                {
                    item.SignatureDate = doc.SignatureDate;
                    item.FilledAt = Date(doc.DateCreated);

                    item.RulesFired = status == DocumentStatus.NEW ? "" : status == DocumentStatus.SIGNED
                        ? DocumentRules.Mark("", DocumentStatus.CONFIRMED, DocumentStatus.SENT, DocumentStatus.SIGNED)
                        : DocumentRules.Mark("", DocumentStatus.CONFIRMED, DocumentStatus.SENT);
                    item.DocumentTemplate = Has(doc.Template)
                        ? db.DocumentTemplateSet.Where(t => t.Name == doc.Template).ToList().FirstOrDefault(t => DealQualification.SameTenant(t.Tenant, p.Deal.Tenant))
                        : null;
                    item.Owner = p.Deal.Owner;
                    item.Tenant = p.Deal.Tenant;
                    item.Deal = p.Deal;
                    item.Product = Has(doc.Product) ? ProductOf(doc.Product) : p.Product;
                    item.Name = doc.Name ?? App.Translations.ExportImport.DimpImportedDocument;
                    item.DocumentNumber = doc.DocumentNumber ?? "";
                    item.DateCreated = Date(doc.DateCreated);

                    item.Body = (doc.PdfGenerated || doc.CustomerSignature || doc.SignatureDate.HasValue
                        ? "<p><strong>" + System.Net.WebUtility.HtmlEncode(App.Translations.ExportImport.DimpImportedText) + "</strong></p>" : "")
                        + ((data.FormatVersion ?? 0) >= 3 && LooksLikeHtml(doc.Body ?? "") ? SafeHtml(doc.Body) : TextHtml(doc.Body));
                    item.Activity = Has(doc.Activity) ? acts.Single(a => a.Source.Name == doc.Activity).Entity : null;
                    item.ConfigStamp = doc.ConfigStamp ?? "";
                });
                if (Has(doc.DocumentNumber)) docs.Add(doc.DocumentNumber, entity);
            }
            foreach (var a in acts.Where(a => Has(a.Source.DocumentNumber))) a.Entity.GeneratedDocument = docs[a.Source.DocumentNumber];
        }
        db.SaveChangesWithoutEventPropagation();
        if (result.ClosedDocumentSteps > 0)
            App.Log.Info($"Deals import: {result.ClosedDocumentSteps} open document step(s) imported as closed, documents are made without an activity now.");
        result.Notes = result.Notes.Distinct().ToList();
        return result;
    }

    internal const string ActivityStateProperty = "ActivityState_ActivityState_Id";
    internal const string DealStateProperty = "DealStage_DealStage_Id";

    internal static Activity NewActivitySnapshot(ActivityState state, Action<Activity> initialize = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var activity = new Activity();
        InitializeSnapshotState(activity, ActivityStateProperty, state.Id);
        initialize?.Invoke(activity);
        return activity;
    }

    internal static Deal NewDealSnapshot(DealStage stage, Action<Deal> initialize = null)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var deal = new Deal();
        InitializeSnapshotState(deal, DealStateProperty, stage.Id);
        initialize?.Invoke(deal);
        return deal;
    }

    internal static T AddInState<T, TState>(Func<T, T> add, T fresh, TState state, Action<T> initialize = null)
        where T : class where TState : class
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(state);
        initialize?.Invoke(fresh);
        var added = add(fresh) ?? throw new InvalidOperationException("Add returned no entity.");
        SetStateWithoutTransition(added, state);
        return added;
    }

    private static void SetStateWithoutTransition<TState>(object entity, TState state) where TState : class
    {
        for (var type = entity.GetType(); type != null; type = type.BaseType)
        {
            var method = type.GetMethod("SetCurrentStateInternal",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                null, new[] { typeof(TState) }, null);
            if (method == null) continue;
            method.Invoke(entity, new object[] { state });
            return;
        }
        throw new InvalidOperationException("This platform version does not support initializing the imported state: " + entity.GetType().Name);
    }

    private static void InitializeSnapshotState(object entity, string stateIdProperty, Guid stateId)
    {
        var property = entity.GetType().GetProperty("DataEntity",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var data = property?.GetValue(entity);
        var stateProperty = data?.GetType().GetProperty(stateIdProperty);
        if (stateProperty?.PropertyType != typeof(Guid) || !stateProperty.CanWrite)
            throw new InvalidOperationException("This platform version does not support initializing the imported state: " + entity.GetType().Name);
        stateProperty.SetValue(data, stateId);
    }

    private static T Unique<T>(IEnumerable<T> candidates, string label, bool required) where T : class
    {
        var matches = candidates.Take(2).ToList();
        if (matches.Count > 1 || (required && matches.Count == 0))
            throw new FormatException(Texts.Format(App.Translations.ExportImport.Dimp28, label));
        return matches.SingleOrDefault();
    }
    private static bool Has(string text) => !string.IsNullOrWhiteSpace(text);
    private static DateTime Date(DateTime value) => value == default ? DateTime.UtcNow : value;

    internal static string TextHtml(string text)
    {
        if (!Has(text)) return "";
        if (LooksLikeHtml(text)) return SafeHtml(text);
        return "<div style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode(DealExportUtils.PlainText(text)) + "</div>";
    }

    private static readonly System.Text.RegularExpressions.Regex HtmlTagRegex = new(
        @"<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9]*)\b(?<attrs>[^<>]*)>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex HtmlAttrRegex = new(
        @"(?<name>[a-zA-Z_:][-a-zA-Z0-9_:.]*)(?:\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s""'=<>`]+)))?", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex DroppedBlockRegex = new(
        @"<!--.*?-->|<(?<tag>script|style|iframe|object|embed|noscript|template|svg|math|textarea|select|button|form)\b[^>]*>.*?</\k<tag>\s*>",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

    private static readonly HashSet<string> SafeTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "br", "hr", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "strong", "b", "em", "i", "u", "s",
        "small", "sub", "sup", "blockquote", "q", "cite", "code", "pre", "mark", "table", "thead", "tbody", "tfoot",
        "tr", "th", "td", "caption", "div", "span", "section", "article", "header", "footer", "aside", "nav",
        "dl", "dt", "dd", "figure", "figcaption", "img"
    };
    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase) { "br", "hr", "img" };

    private static readonly HashSet<string> SafeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "class", "alt", "title", "colspan", "rowspan", "aria-label",
        "data-ai-field", "data-ai-section", "data-fixed-field", "data-price-block",

        "data-price-product", "data-product-section", "data-product-sections"
    };

    private static bool LooksLikeHtml(string text) => HtmlTagRegex.IsMatch(text);

    private static bool SafeImageSource(string src) =>
        System.Text.RegularExpressions.Regex.IsMatch(src, @"^\{\{[a-zA-Z0-9_]+\}\}$")
        || System.Text.RegularExpressions.Regex.IsMatch(src, @"^https://[^\s""'<>\\]+$");

    internal static string SafeHtml(string html)
    {
        var source = DroppedBlockRegex.Replace(html, " ");
        var sb = new System.Text.StringBuilder(source.Length);
        int at = 0;
        foreach (System.Text.RegularExpressions.Match m in HtmlTagRegex.Matches(source))
        {
            sb.Append(EncodeText(source.Substring(at, m.Index - at)));
            at = m.Index + m.Length;
            var name = m.Groups["name"].Value.ToLowerInvariant();
            if (!SafeTags.Contains(name)) continue;
            if (m.Groups["close"].Success) { if (!VoidTags.Contains(name)) sb.Append("</").Append(name).Append('>'); continue; }

            var attrs = new System.Text.StringBuilder();
            string src = null;
            foreach (System.Text.RegularExpressions.Match a in HtmlAttrRegex.Matches(m.Groups["attrs"].Value))
            {
                var attr = a.Groups["name"].Value.ToLowerInvariant();
                var hasValue = a.Groups["v"].Success;
                var value = hasValue ? WebUtility.HtmlDecode(a.Groups["v"].Value) : "";
                if (name == "img" && attr == "src") { if (hasValue) src = value; continue; }
                if (!SafeAttributes.Contains(attr)) continue;
                if (!hasValue && attr != "data-product-sections") continue;
                if (attr == "class") value = System.Text.RegularExpressions.Regex.Replace(value, @"[^a-zA-Z0-9 _-]", "");
                if (!hasValue) attrs.Append(' ').Append(attr);
                else attrs.Append(' ').Append(attr).Append("=\"").Append(WebUtility.HtmlEncode(value)).Append('"');
            }
            if (name == "img")
            {
                if (src == null || !SafeImageSource(src)) continue;
                attrs.Insert(0, " src=\"" + WebUtility.HtmlEncode(src) + "\"");
            }
            sb.Append('<').Append(name).Append(attrs).Append('>');
        }
        sb.Append(EncodeText(source.Substring(at)));
        return sb.ToString();
    }

    private static string EncodeText(string text) => text.Replace("<", "&lt;").Replace(">", "&gt;");
}
