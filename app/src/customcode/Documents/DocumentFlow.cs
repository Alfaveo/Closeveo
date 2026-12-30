namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class DocumentFlow
{

    public static bool IsPublished(GeneratedDocument document) =>
        document != null && document.DocumentStatus != DocumentStatus.CANCELED
        && (document.SignatureDate.HasValue || document.DocumentStatus == DocumentStatus.CONFIRMED
            || document.DocumentStatus == DocumentStatus.SENT || document.DocumentStatus == DocumentStatus.SIGNED);

    public static bool IsLocked(GeneratedDocument document) =>
        document != null && (document.SignatureDate.HasValue || document.DocumentStatus != DocumentStatus.NEW);

    public static bool RewritesLocked(AppDatabase db, GeneratedDocument document)
    {
        if (document == null)
            return false;
        var id = document.Id;
        var stored = db.GeneratedDocumentSet.Where(d => d.Id == id)
            .Select(d => new { d.Body, Draft = d.DocumentStatus == DocumentStatus.NEW && d.SignatureDate == null }).FirstOrDefault();
        return stored != null && !stored.Draft && (stored.Body ?? "") != (document.Body ?? "");
    }

    public static bool CanConfirm(AppDatabase db, GeneratedDocument document) => WhyNotConfirm(db, document) == null;

    public static string WhyNotConfirm(AppDatabase db, GeneratedDocument document)
    {
        if (document == null)
            return App.Translations.Documents.NoDocument;
        if (document.DocumentStatus != DocumentStatus.NEW)
            return null;
        if (DocumentFill.IsRunning(document) || EngineQueue.HasActiveDocumentRun(db, document))
            return App.Translations.Documents.ConfirmStillFilling;
        if (string.IsNullOrWhiteSpace(document.Body))
            return App.Translations.Documents.ConfirmEmpty;
        var notReady = DescribeNotReady(document);
        if (notReady.Length > 0)
            return notReady;
        if (PriceSlots.Sentinel.IsMatch(document.Body))
        {
            var lines = DocumentPrices.Lines(db, document.Deal);
            if (PriceSlots.ForDocument(lines).All(l => l.Optional))
                return App.Translations.Documents.ConfirmNoPrice;
            PriceSlots.Fill(document.Body, lines,
                PriceRenderOptions.ForCurrency(ProductSettings.CurrencyCode(document.Product ?? document.Deal?.Product)),
                out var slotReport);
            if (slotReport.Malformed > 0 || slotReport.Problems.Count > 0 || slotReport.LinesRendered == 0)
                return App.Translations.Documents.ConfirmNoPrice;
        }
        return null;
    }

    public static void OnConfirming(AppDatabase db, GeneratedDocument document, IBusinessContext ctx)
    {
        document.Body = WithCurrentPrices(db, document);
        document.ConfirmedAt = DateTime.Now;
        var user = UserUtils.CurrentAppUser(db, ctx?.User);
        if (user != null) document.ConfirmedBy = user;
        if (!document.FilledAt.HasValue) document.FilledAt = DateTime.Now;
        document.WaitingForInput = false;
        document.ErrorMessage = "";
    }

    public static void OnReopening(AppDatabase db, GeneratedDocument document, IBusinessContext ctx)
    {
        var user = UserUtils.CurrentAppUser(db, ctx?.User);
        if (user != null) document.Owner = user;
    }

    private static string WithCurrentPrices(AppDatabase db, GeneratedDocument document)
        => string.IsNullOrEmpty(document.Body) || !PriceSlots.Sentinel.IsMatch(document.Body)
            ? document.Body ?? ""
            : PriceSlots.Fill(document.Body, DocumentPrices.Lines(db, document.Deal),
                PriceRenderOptions.ForCurrency(ProductSettings.CurrencyCode(document.Product ?? document.Deal?.Product)), out _);

    internal static string StampOf(GeneratedDocument document) => StepRunner.Fingerprint("pdf", document?.Body ?? "");

    public static bool HasCurrentPdf(GeneratedDocument document) =>
        document != null && document.PDF.HasAnyRevision()
        && (string.IsNullOrEmpty(document.PdfStamp) || document.PdfStamp == StampOf(document));

    internal static Contact ContactOf(GeneratedDocument document) =>
        document?.Contact ?? document?.Activity?.Contact ?? document?.SourceActivity?.Contact ?? document?.Deal?.Contact;

    public static string PreparePdf(AppDatabase db, GeneratedDocument document)
    {
        if (document == null) return App.Translations.Documents.PdfFailed;
        if (document.DocumentStatus == DocumentStatus.CANCELED) return App.Translations.Documents.PdfLocked;
        if (IsLocked(document))
            return document.DocumentStatus != DocumentStatus.CONFIRMED && document.PDF.HasAnyRevision() ? App.Translations.Documents.PdfLocked : null;
        if (string.IsNullOrEmpty(document.Body) || !PriceSlots.Sentinel.IsMatch(document.Body)) return null;

        if (PriceSlots.ForDocument(DocumentPrices.Lines(db, document.Deal)).All(l => l.Optional)) return App.Translations.Documents.PdfNoPrice;

        var filled = WithCurrentPrices(db, document);
        if (filled != document.Body)
        {
            document.Body = filled;
            db.SaveChangesWithoutEventPropagation();
        }
        return null;
    }

    internal static string RenderDocumentBody(GeneratedDocument document, string bodyOverride)
    {
        var body = bodyOverride ?? document?.Body ?? "";
        if (document == null || string.IsNullOrEmpty(body))
            return body;

        try
        {
            var deal = document?.Deal;
            var contact = ContactOf(document);
            return FillDocumentPlaceholders(body, deal, contact, document.DocumentNumber, document);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"RenderDocumentBody: document '{document.DocumentNumber}' — placeholders could not be "
                + $"resolved ({ex.Message}); rendering the stored body.");
            return body;
        }
    }

    private static string ReplaceUnlessBlank(string text, string token, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !text.Contains(token))
            return text;
        return text.Replace(token, value.Trim());
    }

    private static string CompanySeat(Company company)
    {
        if (company == null)
            return "";
        if (!string.IsNullOrWhiteSpace(company.Adress))
            return company.Adress.Trim();

        var town = $"{company.ZIP} {company.City}".Trim();
        var parts = new[] { company.Street, town }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim());
        return string.Join(", ", parts);
    }

    public static string FillDocumentPlaceholders(string template, Deal deal, Contact contact, string documentNumber = null, GeneratedDocument document = null)
    {
        if (string.IsNullOrEmpty(template))
            return template;

        var result = template
            .Replace("{{customer_contact}}", $"{contact?.Name ?? ""} {contact?.Surname ?? ""}".Trim())
            .Replace("{{customer_company}}", deal?.Company?.Name ?? "")
            .Replace("{{solution_name}}", deal?.Product?.Name ?? "")
            .Replace("{{offer_date}}", DateTime.Now.ToString("d.M.yyyy"))
            .Replace("{{valid_until}}", DateTime.Now.AddDays(10).ToString("d.M.yyyy"))

            .Replace("{{document_date}}", DateTime.Now.ToString("d. MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-US")))
            .Replace("{{deal_owner}}", deal?.Owner?.Name ?? "")
            .Replace("{{customer_contact_role}}", contact?.Role ?? "");

        var company = deal?.Company;
        result = ReplaceUnlessBlank(result, "{{customer_company_ico}}", company?.ICO);
        result = ReplaceUnlessBlank(result, "{{customer_company_address}}", CompanySeat(company));
        result = ReplaceUnlessBlank(result, "{{customer_company_court_mark}}", company?.CourtMark);

        result = TenantIdentity.Fill(result, deal?.Tenant ?? document?.Tenant);

        var number = documentNumber ?? document?.DocumentNumber;
        if (!string.IsNullOrEmpty(number))
            result = result
                .Replace("{{document_number}}", number)
                .Replace("{{offer_number}}", number);

        if (document != null)
        {
            var link = CustomerUrl(document);
            result = result
                .Replace("{{document_link}}", link)
                .Replace("{{offer_link}}", link);
        }

        return result;
    }

    public static void HandleDocumentSigned(AppDatabase db, GeneratedDocument document)
    {
        if (document == null)
            return;

        IssueSignedPdf(db, document);

        if (document.DocumentStatus == DocumentStatus.SIGNED)
            return;

        if (document.CanChangeState(DocumentStatus.SIGNED))
        {
            document.DocumentStatus = DocumentStatus.SIGNED;
            db.SaveChanges();
        }
        else
            App.Log.Warning($"HandleDocumentSigned: document '{document.DocumentNumber}' cannot move from "
                + $"'{document.DocumentStatus?.Code ?? "-"}' to 'SIGNED' - the signature IS recorded, only the status stays.");
    }

    private static bool UpsertAttachment(AppDatabase db, Deal deal, Activity activity,
        DocumentType type, string fileName, byte[] content)
    {
        try
        {

            var existing = (activity != null
                    ? db.AttachmentSet.Where(a => a.Activity == activity).ToList()
                    : db.AttachmentSet.Where(a => a.Deal == deal).ToList().Where(a => a.Activity == null).ToList())
                .FirstOrDefault(a => string.Equals(a.Name, fileName, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {

                existing = db.AttachmentSet.Add(activity != null
                    ? new Attachment { Name = fileName, Activity = activity }
                    : new Attachment { Name = fileName, Deal = deal });
                if (type != null) existing.DocumentType = type;
                db.SaveChanges();
            }

            existing.File.AddRevision(fileName, content);
            db.SaveChanges();
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"AttachIssuedPdf: attachment '{fileName}' could not be stored ({ex.Message}). "
                + "The document and its PDF are issued.");
            return false;
        }
    }

    internal static void AttachIssuedPdf(AppDatabase db, GeneratedDocument document,
        string fileName, byte[] content)
    {
        if (document == null || content == null || content.Length == 0)
            return;

        var deal = document.Deal;
        if (deal != null)
            UpsertAttachment(db, deal, null, document.DocumentType, fileName, content);
        else
            App.Log.Info($"AttachIssuedPdf: document '{document.DocumentNumber}' has no deal "
                + "(an NDA issued before one exists), so no archive attachment is created.");

        var carriers = db.ActivitySet
            .Where(a => a.GeneratedDocument == document
                && a.Type == ActivityType.OutgoingEmail
                && a.ActivityState != ActivityState.CLOSE
                && a.ActivityState != ActivityState.CANCEL
                && !a.EmailQueued)
            .ToList();

        foreach (var carrier in carriers)
            UpsertAttachment(db, null, carrier, document.DocumentType, fileName, content);

        App.Log.Info($"AttachIssuedPdf: '{fileName}' → deal {(deal != null ? "yes" : "no")}, "
            + $"{carriers.Count} e-mail(s).");
    }

    internal static void IssueSignedPdf(AppDatabase db, GeneratedDocument document)
    {
        if (document == null)
            return;

        if (HasSignatureSlot(document.Body))
        {
            StepRunner.TryIssueDocumentPdf(document, fileSuffix: "-signed", db: db);
            return;
        }

        try
        {

            var signature = TemplateObject.FileUrls.Embedded(document.CustomerSignature);
            var signatureImg = signature.Length == 0 ? ""
                : $"<img src=\"{signature}\" style=\"max-height:80px;max-width:300px\" alt=\"signature\" />";

            var signedBody = (document.Body ?? "")
                + "<div class=\"signature-block\" style=\"margin-top:32px;page-break-inside:avoid\">"

                + "<p>" + Texts.In(document.Tenant ?? document.Deal?.Tenant, () => App.Translations.Documents.SignedByCustomer,
                    (document.SignatureDate ?? DateTime.Now).ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.GetCultureInfo("en-US"))) + "</p>"
                + signatureImg
                + "</div>";

            StepRunner.TryIssueDocumentPdf(document, bodyOverride: signedBody, fileSuffix: "-signed", db: db);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"IssueSignedPdf: the signed PDF of document '{document?.DocumentNumber}' could not be "
                + $"issued ({ex.Message}). The signature is stored; the PDF can be regenerated with the button.");
        }
    }

    internal static bool HasSignatureSlot(string body)
        => !string.IsNullOrEmpty(body) && BodyTokenRegex.Matches(body).Cast<Match>()
            .Any(m => string.Equals(m.Groups[1].Value, "customer_signature_url", StringComparison.OrdinalIgnoreCase));

    internal static string FindBlockingDocument(AppDatabase db, Activity activity)
    {
        var source = activity?.PreviousActivity;
        if (source == null)
            return null;

        if (ScriptPersonalization.LatestUsableDocument(db, activity.Deal, "FindBlockingDocument") != null)
            return null;

        var recent = DateTime.Now.AddMinutes(-ActivityStatus.AiStaleAfterMinutes);
        var document = db.GeneratedDocumentSet
            .Where(d => d.SourceActivity == source && d.FilledAt == null && d.DocumentStatus == DocumentStatus.NEW)
            .ToList().FirstOrDefault(d => DocumentFill.IsRunning(d) || d.DateCreated >= recent);
        if (document != null)
            return document.Name;

        return db.ActivitySet
            .Where(a => a.Id != activity.Id && a.Type == ActivityType.Document && a.PreviousActivity == source
                && a.GeneratedDocument == null && a.DateCreated >= recent
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList().FirstOrDefault()?.Name;
    }

    private static bool CarriesDocumentLink(string body) => EmailText.HasUnfilledDocumentLink(body);

    internal static GeneratedDocument DocumentOf(AppDatabase db, Activity email)
    {
        var previous = email?.PreviousActivity;
        return email?.GeneratedDocument
            ?? (previous == null ? null : db.GeneratedDocumentSet.FirstOrDefault(o => o.Activity == previous));
    }

    internal static GeneratedDocument AdoptDealDocument(AppDatabase db, Activity email, string text)
    {
        if (db == null || email == null || email.Type != ActivityType.OutgoingEmail || email.Deal == null
            || !CarriesDocumentLink(text) || DocumentOf(db, email) != null)
            return null;

        var step = email.PreviousActivity;
        if (step != null && step.Type == ActivityType.Document && !ActivityUtils.IsCancelled(step)
            && StepRunner.IsDocumentStep(step.DefaultActivity))
            return null;

        var document = ScriptPersonalization.LatestUsableDocument(db, email.Deal, "AdoptDealDocument");
        if (document == null)
        {
            App.Log.Info($"DocumentFlow: '{email.Name}' links a document and deal '{email.Deal.Name}' has no usable one yet "
                + "- the link stays a token until there is one.");
            return null;
        }

        email.GeneratedDocument = document;
        App.Log.Info($"DocumentFlow: '{email.Name}' sends document '{document.DocumentNumber}' of deal '{email.Deal.Name}' "
            + "(the newest usable one; no document step precedes the e-mail).");
        return document;
    }

    internal static bool WaitsForDocument(AppDatabase db, Activity email, string templateBody = null)
    {
        if (email == null || email.Type != ActivityType.OutgoingEmail)
            return false;
        if (!CarriesDocumentLink(templateBody ?? email.DefaultActivity?.Description ?? email.Description))
            return false;

        var document = DocumentOf(db, email);
        if (document != null)
            return document.DocumentStatus == DocumentStatus.NEW && !IsPublished(document);

        var step = email.PreviousActivity;
        return step != null && step.Type == ActivityType.Document && !ActivityUtils.IsCancelled(step)
            && StepRunner.IsDocumentStep(step.DefaultActivity);
    }

    public static bool LinksToDraft(Activity email)
    {
        var document = email?.GeneratedDocument;
        return document != null && email.Type == ActivityType.OutgoingEmail && document.DocumentStatus == DocumentStatus.NEW
            && !IsPublished(document) && !string.IsNullOrEmpty(email.Description)
            && email.Description.Contains(App.Urls.Pages.Document_public.GeneratePublic(document));
    }

    public static Activity EmailFor(AppDatabase db, GeneratedDocument document, IBusinessContext ctx)
    {
        if (!IsPublished(document))
            throw new BusinessException(App.Translations.Documents.EmailWaitsForConfirmation);

        var open = db.ActivitySet
            .Where(a => a.GeneratedDocument == document && a.Type == ActivityType.OutgoingEmail && !a.EmailQueued
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .OrderByDescending(a => a.DateCreated).ToList().FirstOrDefault();
        if (open != null)
            return open;

        var deal = document.Deal;
        var contact = ContactOf(document);
        var tenant = document.Tenant ?? deal?.Tenant;
        var url = CustomerUrl(document);
        var email = db.ActivitySet.Add(new Activity
        {
            Name = ActivityUtils.ComposeActivityName(Texts.In(tenant, () => App.Translations.Documents.EmailName, document.DocumentNumber), deal, contact),
            Type = ActivityType.OutgoingEmail,
            ActivityState = ActivityState.NEW,
            AssignedTo = UserUtils.CurrentAppUser(db, ctx?.User) ?? document.Owner ?? deal?.Owner,
            Deal = deal,
            DealStage = deal?.DealStage ?? DealStage._0NONE,
            Contact = contact,
            Product = document.Product,
            GeneratedDocument = document,
            PreviousActivity = document.SourceActivity,
            PlannedTo = DateTime.Now,
            Source = ActivitySource.Manual,
            Tenant = tenant,
            EmailSubject = Texts.In(tenant, () => App.Translations.Documents.EmailSubject, document.DocumentNumber),
            Description = "<p>" + System.Net.WebUtility.HtmlEncode(Texts.In(tenant, () => App.Translations.Documents.EmailText, document.DocumentNumber))
                + $" <a href=\"{url}\">{url}</a></p>",
        });
        email.EmailToEmail = ActivityIntake.RecipientEmail(email);

        ActivityIntake.PrepareEmailBody(db, email, null, contact, allowAi: false);
        db.SaveChanges();
        return email;
    }

    private static Activity[] EmailsWaitingForDocument(AppDatabase db, GeneratedDocument document)
    {
        var step = document.Activity;
        return db.ActivitySet
            .Where(a => a.Type == ActivityType.OutgoingEmail && a.WaitingForPreviousActivity
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                && (a.GeneratedDocument == document || (step != null && a.PreviousActivity == step)))
            .ToArray();
    }

    internal static void ReleaseEmailsWaitingForDocument(AppDatabase db, GeneratedDocument document)
    {
        foreach (var email in EmailsWaitingForDocument(db, document))
        {
            try
            {
                if (email.GeneratedDocument == null) email.GeneratedDocument = document;
                email.WaitingForPreviousActivity = false;
                ActivityIntake.PrepareEmailBody(db, email, email.DefaultActivity, email.Contact ?? email.Deal?.Contact);
                db.SaveChanges();
                App.Log.Info($"DocumentFlow: '{email.Name}' released - its document is confirmed, the link is in the body.");
            }
            catch (Exception ex)
            {
                App.Log.Error($"DocumentFlow: releasing '{email.Name}' after its document failed", ex);
            }
        }

        FillLinksOfOpenEmails(db, document);
    }

    internal static string FillDocumentLink(string text, GeneratedDocument document)
    {
        if (string.IsNullOrEmpty(text) || document == null)
            return text;
        var link = CustomerUrl(document);
        return EmailText.ReviveDocumentLink(text).Replace("{{document_link}}", link).Replace("{{offer_link}}", link);
    }

    private static void FillLinksOfOpenEmails(AppDatabase db, GeneratedDocument document)
    {
        var deal = document?.Deal;
        if (deal == null)
            return;

        var emails = db.ActivitySet
            .Where(a => a.Deal == deal && a.Type == ActivityType.OutgoingEmail && !a.EmailQueued && !a.WaitingForPreviousActivity
                && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList()
            .Where(a => a.GeneratedDocument == null && EmailText.HasUnfilledDocumentLink(a.Description))
            .ToList();

        foreach (var email in emails)
        {
            try
            {

                email.GeneratedDocument = document;

                var baseline = ActivityEvidence.GetDescriptionBaseline(email);
                if (!string.IsNullOrWhiteSpace(baseline))
                    ActivityEvidence.SetDescriptionBaseline(email, FillDocumentLink(baseline, document));
                email.Description = FillDocumentLink(email.Description, document);
                db.SaveChanges();
                App.Log.Info($"DocumentFlow: '{email.Name}' got the link of document '{document.DocumentNumber}', confirmed after the e-mail was written.");
            }
            catch (Exception ex)
            {
                App.Log.Error($"DocumentFlow: the link of '{email.Name}' could not be filled after its document was confirmed", ex);
            }
        }
    }

    internal static void CancelEmailsWaitingForDocument(AppDatabase db, GeneratedDocument document)
    {
        var emails = EmailsWaitingForDocument(db, document);
        foreach (var email in emails)
        {
            email.WaitingForPreviousActivity = false;
            if (email.CanChangeState(ActivityState.CANCEL))
                email.ActivityState = ActivityState.CANCEL;
            App.Log.Info($"DocumentFlow: '{email.Name}' cancelled - the document it was to send was cancelled.");
        }
        if (emails.Length > 0)
            db.SaveChangesWithoutEventPropagation();
    }

    internal static void CancelWithDocumentStep(AppDatabase db, Activity documentActivity)
    {
        if (documentActivity == null || documentActivity.Type != ActivityType.Document)
            return;

        try
        {
            foreach (var document in db.GeneratedDocumentSet.Where(o => o.Activity == documentActivity).ToArray())
                CancelDraft(db, document, $"its step '{documentActivity.Name}' was cancelled");
        }
        catch (Exception ex)
        {
            App.Log.Error($"DocumentFlow: cancelling the document of '{documentActivity.Name}' failed", ex);
        }
    }

    internal static bool CancelDraft(AppDatabase db, GeneratedDocument document, string why)
    {
        if (IsLocked(document) || !document.CanChangeState(DocumentStatus.CANCELED))
            return false;
        document.DocumentStatus = DocumentStatus.CANCELED;
        db.SaveChanges();
        App.Log.Info($"DocumentFlow: draft '{document.DocumentNumber}' cancelled - {why}.");
        return true;
    }

    internal static void RePersonalizeScriptsWaitingForDocument(AppDatabase db, GeneratedDocument document)
    {
        var source = document?.SourceActivity;
        if (source == null)
            return;

        var waiting = db.ActivitySet
            .Where(a => a.PreviousActivity == source
                && a.WaitingForPreviousActivity
                && a.ActivityState != ActivityState.CANCEL
                && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting))
            .ToArray();

        foreach (var sibling in waiting)
        {
            try
            {
                App.Log.Info($"RePersonalize: re-personalizing '{sibling.Name}' now that document '{document.DocumentNumber}' is filled.");
                ScriptPersonalization.AiEnrichActivityDescription(db, sibling);
            }
            catch (Exception ex)
            {
                App.Log.Error($"RePersonalize: re-personalizing '{sibling.Name}' after the document failed", ex);
            }
        }
    }

    internal enum DocumentBodyFault { None, Empty, Blocked, NotHtml, TemplateMissing, TooShort, MarkersDropped }

    internal static bool IsUsableDocumentBody(string raw, string previousTemplate, out string reason)
        => IsUsableDocumentBody(raw, previousTemplate, out reason, out _);

    internal static bool IsUsableDocumentBody(string raw, string previousTemplate, out string reason,
        out DocumentBodyFault fault)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = App.Translations.Documents.AiEmpty;
            fault = DocumentBodyFault.Empty;
            return false;
        }

        var trimmed = raw.TrimStart();

        if (trimmed.StartsWith("GENERATION_BLOCKED", StringComparison.OrdinalIgnoreCase))
        {
            reason = App.Translations.Documents.AiBlocked;
            fault = DocumentBodyFault.Blocked;
            return false;
        }

        if (!trimmed.StartsWith("<"))
        {
            reason = App.Translations.Documents.AiNotHtml;
            fault = DocumentBodyFault.NotHtml;
            return false;
        }

        if (trimmed.StartsWith("OFFER_TEMPLATE_MISSING", StringComparison.OrdinalIgnoreCase))
        {
            reason = App.Translations.Documents.AiNoTemplate;
            fault = DocumentBodyFault.TemplateMissing;
            return false;
        }

        if (!string.IsNullOrWhiteSpace(previousTemplate) && raw.Length < previousTemplate.Length / 4)
        {
            reason = Texts.Format(App.Translations.Documents.AiTooShort, raw.Length, previousTemplate.Length);
            fault = DocumentBodyFault.TooShort;
            return false;
        }

        var expected = CountFieldMarkers(previousTemplate);
        if (expected >= 5)
        {
            var kept = CountFieldMarkers(raw);
            if (kept * 2 < expected)
            {
                reason = Texts.Format(App.Translations.Documents.AiOwnDocument, kept, expected);
                fault = DocumentBodyFault.MarkersDropped;
                return false;
            }
        }

        reason = null;
        fault = DocumentBodyFault.None;
        return true;
    }

    private static readonly Regex FieldMarkerRegex = new Regex(
        @"\bdata-(?:ai-field|ai-section|fixed-field)\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FieldMarkerNameRegex = new Regex(
        @"\bdata-(?:ai-field|ai-section|fixed-field)\s*=\s*[""']?(?<name>[^""'\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static int CountFieldMarkers(string html)
        => string.IsNullOrEmpty(html) ? 0 : FieldMarkerRegex.Matches(html).Count;

    internal static IReadOnlyList<string> FieldMarkerNames(string html)
    {
        var names = new List<string>();
        if (string.IsNullOrEmpty(html))
            return names;

        foreach (Match m in FieldMarkerNameRegex.Matches(html))
        {
            var name = m.Groups["name"].Value;
            if (!names.Contains(name))
                names.Add(name);
        }
        return names;
    }

    internal static string TemplateMarkerRetryReminder(string template, int kept)
    {
        var expected = CountFieldMarkers(template);
        if (expected == 0)
            return "";

        var names = FieldMarkerNames(template);
        var listed = string.Join(", ", names.Take(40));

        return "REMINDER — your previous answer did not keep the template: it kept "
             + $"{kept} of the {expected} elements marked with a data-ai-field, data-ai-section or data-fixed-field "
             + "attribute. Fill in the HTML template given above; do not write a document of your own. Every element "
             + "carrying one of these attributes MUST stay in the output with the attribute unchanged: "
             + $"{listed}. Replace only the text inside them and keep the surrounding structure and classes.";
    }

    private static readonly HashSet<string> TokensAllowedInBody = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "product_CSS_url", "product_logo_url", "references_logo_url", "customer_company",
        "customer_signatory_name", "customer_signatory_role", "customer_logo_url", "customer_signature_url",
        "date_signed", "provider_signature_url",
        "customer_company_ico", "customer_company_address", "customer_company_court_mark",
        "document_link", "offer_link",
    };

    private static readonly Regex BodyTokenRegex = new Regex(@"\{\{\s*([A-Za-z0-9_.]+)\s*\}\}", RegexOptions.Compiled);

    public static IReadOnlyList<string> UnfilledTokens(string body)
    {
        var tokens = new List<string>();
        if (string.IsNullOrEmpty(body))
            return tokens;

        foreach (Match m in BodyTokenRegex.Matches(body))
        {
            var name = m.Groups[1].Value;
            if (!TokensAllowedInBody.Contains(name) && !tokens.Contains(name))
                tokens.Add(name);
        }
        return tokens;
    }

    public static bool IsReadyForCustomer(GeneratedDocument document)
    {
        if (document == null)
            return false;

        if (document.DocumentStatus == DocumentStatus.SENT || document.DocumentStatus == DocumentStatus.SIGNED
            || document.SignatureDate.HasValue)
            return true;

        return !string.IsNullOrWhiteSpace(document.Body) && UnfilledTokens(document.Body).Count == 0;
    }

    public static string CustomerUrl(GeneratedDocument document)
        => document == null ? "" : App.Urls.Pages.Document_public.GeneratePublic(document) + "?displayAsModal=True";

    public static string DescribeNotReady(GeneratedDocument document)
    {
        if (document == null || IsReadyForCustomer(document))
            return "";

        var tokens = UnfilledTokens(document.Body);
        var named = string.Join(", ", tokens.Take(5).Select(t => "{{" + t + "}}"))
            + (tokens.Count > 5 ? ", …" : "");

        return Texts.Format(App.Translations.Documents.NotReady, tokens.Count, named);
    }

    internal static bool IsUsableDocument(GeneratedDocument document, out string reason)
    {
        if (document == null)
        {
            reason = App.Translations.Documents.NoDocument;
            return false;
        }

        if (!document.FilledAt.HasValue && !IsLocked(document))
        {
            reason = App.Translations.Documents.ConfirmStillFilling;
            return false;
        }

        if (!IsUsableDocumentBody(document.Body, null, out reason))
            return false;

        if (!IsReadyForCustomer(document))
        {
            reason = Texts.Format(App.Translations.Documents.StillUnfilled, string.Join(", ", UnfilledTokens(document.Body).Take(5)));
            return false;
        }

        reason = null;
        return true;
    }
}
