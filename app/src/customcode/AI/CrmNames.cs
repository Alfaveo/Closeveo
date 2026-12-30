namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;

internal static class CrmNames
{
    internal sealed class Names
    {
        public string Contact;
        public string Company;
        public string Seller;

        public bool IsEmpty => Contact == null && Company == null && Seller == null;
    }

    internal static Names Of(Activity activity)
    {
        if (activity == null)
            return new Names();

        var contact = DealContacts.ContactOf(activity);
        var company = ActivityUtils.NullIfBlank(activity.Deal?.Company?.Name)
            ?? ActivityUtils.NullIfBlank(contact?.Company?.Name);

        return new Names
        {
            Contact = FullName(contact),
            Company = company?.Trim(),
            Seller = ActivityUtils.NullIfBlank(ActivityUtils.SafeAssignedTo(activity)?.Name)?.Trim(),
        };
    }

    internal static Names Of(GeneratedDocument document)
    {
        if (document == null)
            return new Names();
        var contact = DocumentFlow.ContactOf(document);
        var company = ActivityUtils.NullIfBlank(document.Deal?.Company?.Name)
            ?? ActivityUtils.NullIfBlank(contact?.Company?.Name);
        return new Names
        {
            Contact = FullName(contact),
            Company = company?.Trim(),
            Seller = ActivityUtils.NullIfBlank((document.Deal?.Owner ?? document.Owner)?.Name)?.Trim(),
        };
    }

    internal static string FullName(Contact contact) =>
        contact == null ? null : ActivityUtils.NullIfBlank($"{contact.Name?.Trim()} {contact.Surname?.Trim()}".Trim());

    internal static string ContextBlock(AppDatabase db, Activity activity) => ContextBlock(db, Of(activity));

    internal static string ContextBlock(AppDatabase db, Names names)
    {
        if (names == null || names.IsEmpty)
            return "";

        var sb = new StringBuilder("CRM facts - the authoritative spelling of names:\n");
        if (names.Contact != null) sb.Append("- Customer contact: ").Append(names.Contact).Append('\n');
        if (names.Company != null) sb.Append("- Customer company: ").Append(names.Company).Append('\n');
        if (names.Seller != null) sb.Append("- Seller (our side): ").Append(names.Seller).Append('\n');

        var rule = SystemTexts.Get(db, DefaultPromptFor.NAME_SPELLING);
        return sb.Append(rule).Append("\n\n").ToString();
    }

    internal static string TranscriptSpellingHint(AppDatabase db, string contact, string company, string seller)
    {
        var known = new List<string>();
        if (!string.IsNullOrWhiteSpace(contact)) known.Add(contact.Trim());
        if (!string.IsNullOrWhiteSpace(company)) known.Add(company.Trim());
        if (!string.IsNullOrWhiteSpace(seller)) known.Add(seller.Trim());
        if (known.Count == 0)
            return "";

        var hint = SystemTexts.Fill(SystemTexts.Get(db, DefaultPromptFor.TRANSCRIPT_SPELLING),
            new Dictionary<string, string> { ["names"] = "\"" + string.Join("\"; \"", known) + "\"" });
        return string.IsNullOrWhiteSpace(hint) ? "" : "\n\n" + hint;
    }
}
