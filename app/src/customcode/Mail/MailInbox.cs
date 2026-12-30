namespace Closeveo;

using System;
using System.Collections.Generic;

public static class MailInbox
{

    internal static Func<MailAccount, int, List<ImapEmailService.EmailMetadata>> ListOverride = null;
    internal static Func<MailAccount, ImapEmailService.EmailMetadata, ImapEmailService.IncomingMessage> FetchOverride = null;

    public static List<ImapEmailService.EmailMetadata> List(AppDatabase db, MailAccount account, int days)
    {
        if (ListOverride != null)
            return ListOverride(account, days);
        return account.IsOutlook
            ? GraphMail.ListInbox(db, account, days)
            : new ImapEmailService().FetchInboxLast4Days(account, days);
    }

    public static ImapEmailService.IncomingMessage Fetch(AppDatabase db, MailAccount account, ImapEmailService.EmailMetadata meta)
    {
        if (FetchOverride != null)
            return FetchOverride(account, meta);
        return account.IsOutlook
            ? GraphMail.FetchMessage(db, account, meta)
            : ImapEmailService.FetchMessage(account, meta);
    }

    public static List<ImapEmailService.IncomingAttachment> FetchAttachments(AppDatabase db, MailAccount account, string key)
    {
        if (FetchOverride != null)
            return FetchOverride(account, new ImapEmailService.EmailMetadata { ImapUid = key })?.Attachments
                ?? new List<ImapEmailService.IncomingAttachment>();
        return account.IsOutlook
            ? GraphMail.FetchAttachments(db, account, key)
            : ImapEmailService.FetchAttachments(account, key);
    }
}
