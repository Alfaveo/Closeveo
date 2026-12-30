namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

public static class TemplateService
{

    private static readonly HashSet<string> DeferredToDocumentPass =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "customer_contact",
            "customer_company",
            "customer_contact_role",
            "customer_company_ico",
            "customer_company_address",
            "customer_company_court_mark",
            "solution_name",
            "deal_owner",
            "offer_date",
            "valid_until",
            "document_date",
            "offer_number",
            "document_number",
            "offer_link",
            "document_link",
        };

    public static string Render(
        string templateContent,
        Activity activity = null,
        Contact contact = null,
        Deal deal = null,
        bool preserveUnresolved = false)
    {
        var cleanContent = CleanTemplateContent(templateContent);

        if (string.IsNullOrWhiteSpace(cleanContent))
            return cleanContent;

        return ReplaceKnownPlaceholders(cleanContent, activity, contact, deal, preserveUnresolved);
    }

    public static IReadOnlyCollection<string> KnownTokens =>
        BuildReplacements(null, null, null).Keys.ToList();

    public static List<string> UnknownTokens(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        var known = new HashSet<string>(KnownTokens, StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(text, @"\{\{\s*(.*?)\s*\}\}"))
        {
            var key = match.Groups[1].Value.Trim();
            if (key.Length == 0 || known.Contains(key) || DeferredToDocumentPass.Contains(key))
                continue;
            if (!result.Contains(key, StringComparer.OrdinalIgnoreCase))
                result.Add(key);
        }
        return result;
    }

    private static Dictionary<string, string> BuildReplacements(
        Activity activity,
        Contact contact,
        Deal deal)
    {
        var resolvedContact = contact ?? deal?.Contact;

        var rawName = (resolvedContact?.Name ?? "").Trim();
        var contactSurname = resolvedContact?.Surname ?? "";
        var contactFirstName = FirstToken(rawName);

        var contactNameSurname = string.IsNullOrWhiteSpace(contactSurname)
            ? rawName
            : $"{contactFirstName} {contactSurname}".Trim();

        var companyName = Blank(deal?.Company?.Name)
            ?? Blank(resolvedContact?.Company?.Name)
            ?? Blank(resolvedContact?.NewCompany)
            ?? "";
        var companyIco = Blank(deal?.Company?.ICO)
            ?? Blank(resolvedContact?.Company?.ICO)
            ?? Blank(resolvedContact?.NewICO)
            ?? "";

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["contact.Name"] = contactFirstName,

            ["contact.FirstName"] = contactFirstName,
            ["contact.FirstNameVocative"] = contactFirstName,

            ["contact.Surname"] = contactSurname,
            ["contact.NameSurname"] = contactNameSurname,
            ["contact.Email"] = resolvedContact?.Email ?? "",
            ["contact.Phone"] = resolvedContact?.Phone ?? "",
            ["contact.LinkedIn"] = resolvedContact?.LinkedIn ?? "",
            ["contact.NewCompany"] = Blank(resolvedContact?.NewCompany) ?? companyName,
            ["contact.NewICO"] = Blank(resolvedContact?.NewICO) ?? companyIco,
            ["contact.Role"] = resolvedContact?.Role ?? "",

            ["lead.Name"] = Blank(contactNameSurname) ?? deal?.Name ?? "",
            ["lead.ContactEmail"] = resolvedContact?.Email ?? "",
            ["lead.ContactPhone"] = resolvedContact?.Phone ?? "",
            ["lead.CompanyName"] = companyName,
            ["lead.CompanyICO"] = companyIco,

            ["deal.Name"] = deal?.Name ?? "",

            ["company.Name"] = companyName,
            ["deal.Value"] = FormatDecimal(deal?.Value),
            ["deal.Probability"] = FormatDecimal(deal?.Probability),

            ["activity.Name"] = activity?.Name ?? "",

            ["user.Name"] = activity?.AssignedTo?.Name ?? "",
            ["user.Email"] = activity?.AssignedTo?.Email ?? "",

            ["user.FirstName"] = FirstToken(activity?.AssignedTo?.Name ?? ""),
        };

        foreach (var (token, value) in TenantIdentity.Tokens(activity?.Tenant ?? deal?.Tenant))
            replacements[token] = value;

        return replacements;
    }

    private static string ReplaceKnownPlaceholders(
        string content,
        Activity activity,
        Contact contact,
        Deal deal,
        bool preserveUnresolved)
    {
        var replacements = BuildReplacements(activity, contact, deal);

        var body = WidgetGuard.Protect(content, out var widgets);

        var unknownKeys = new List<string>();
        var deferredKeys = new List<string>();
        var emptyKeys = new List<string>();

        var rendered = Regex.Replace(
            body,
            @"\{\{\s*(.*?)\s*\}\}",
            match =>
            {
                var key = match.Groups[1].Value.Trim();

                if (key.Length == 0)
                    return match.Value;

                if (!replacements.TryGetValue(key, out var value))
                {

                    if (preserveUnresolved)
                        return match.Value;

                    if (DeferredToDocumentPass.Contains(key))
                    {
                        if (!deferredKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                            deferredKeys.Add(key);
                    }
                    else if (!unknownKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                    {
                        unknownKeys.Add(key);
                    }

                    return $"[{key}]";
                }

                if (string.IsNullOrWhiteSpace(value))
                {

                    if (preserveUnresolved)
                        return match.Value;

                    if (!emptyKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                        emptyKeys.Add(key);

                    return "";
                }

                return value;
            });

        if (unknownKeys.Count > 0)
            App.Log.Warning("TemplateService.Render: unknown token(s) left in the output as [token]: "
                + string.Join(", ", unknownKeys));

        if (deferredKeys.Count > 0)
        {
            var deferredTokens = "document token(s) left as [token] for "
                + "DocumentFlow.FillDocumentPlaceholders to substitute: " + string.Join(", ", deferredKeys);

            if (activity == null)
            {
                App.Log.Info("TemplateService.Render: " + deferredTokens);
            }
            else
            {
                var activityName = activity.Name ?? "-";
                App.Log.Warning($"TemplateService.Render: '{activityName}' — {deferredTokens} — the document "
                    + "pass has already run on this path, so nothing else will fill them and they reach the "
                    + "customer as [token].");
            }
        }

        if (emptyKeys.Count > 0)
            App.Log.Debug("TemplateService.Render: known token(s) resolved to an empty value and were removed: "
                + string.Join(", ", emptyKeys));

        return WidgetGuard.Restore(rendered, widgets, out _);
    }

    private static string Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string FirstToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var parts = value.Trim().Split(new[] { ' ', '\t', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "" : parts[0];
    }

    private static string FormatDecimal(decimal? value)
    {
        return value.HasValue
            ? value.Value.ToString(CultureInfo.InvariantCulture)
            : "";
    }

    public static string CleanTemplateContent(string templateContent)
    {
        if (string.IsNullOrEmpty(templateContent))
            return templateContent;

        templateContent = templateContent.Replace("\u200B", "");
        templateContent = templateContent.Replace("\uFEFF", "");

        return templateContent;
    }
}

public class TemplateObject
{
    public class MainNotifyModel
    {
        public string Title { get; set; }
        public string Message { get; set; }
        public string Link { get; set; }
        public string Content { get; set; }
    }

    public class DocumentTemplate
    {
        public GeneratedDocument Document { get; set; }
        public string Body { get; set; }

        public bool ForPdf { get; set; }
        public string Src(Jetveo.Runtime.Api.Documents.IDocument file) => ForPdf ? FileUrls.Embedded(file) : FileUrls.Address(file);
    }

    public static class FileUrls
    {
        public static string Address(Jetveo.Runtime.Api.Documents.IDocument file) =>
            file == null || !file.HasAnyRevision() ? "" : App.Urls.Documents.Generate(file.GetLatestRevision());

        public static string Embedded(Jetveo.Runtime.Api.Documents.IDocument file)
        {
            if (file == null || !file.HasAnyRevision())
                return "";
            try
            {
                var revision = file.GetLatestRevision();
                var content = revision?.Content;
                return content == null || content.Length == 0
                    ? ""
                    : $"data:{MimeOf(revision.FileExtension, content)};base64,{Convert.ToBase64String(content)}";
            }
            catch (Exception ex)
            {
                App.Log.Warning($"FileUrls: a file of a document could not be read for its PDF ({ex.Message}); the PDF is without it.");
                return "";
            }
        }

        internal static string MimeOf(string extension, byte[] content)
        {
            switch ((extension ?? "").TrimStart('.').ToLowerInvariant())
            {
                case "css": return "text/css;charset=utf-8";
                case "svg": return "image/svg+xml";
                case "png": return "image/png";
                case "jpg":
                case "jpeg": return "image/jpeg";
                case "gif": return "image/gif";
                case "webp": return "image/webp";
            }
            if (content != null && content.Length > 3)
            {
                if (content[0] == 0x89 && content[1] == 0x50) return "image/png";
                if (content[0] == 0xFF && content[1] == 0xD8) return "image/jpeg";
                if (content[0] == 0x47 && content[1] == 0x49) return "image/gif";
                if (content[0] == 0x52 && content[1] == 0x49) return "image/webp";
                if (content[0] == (byte)'<') return "image/svg+xml";
            }
            return "application/octet-stream";
        }
    }

    public class ProductTemplate
    {
        public Product Product { get; set; }
        public string Body { get; set; }
    }
    public class ActivityMapTemplateModel
    {
        public Product Product { get; set; }
        public AppDatabase db { get; set; }
    }

    public class MarkdownToHtml
    {
        public string Content { get; set; }
    }
}
