namespace Closeveo;

using System;
using System.Linq;

public static class MailboxStatus
{

    public static IQueryable<Mailbox> OfUser(AppDatabase db, IBusinessContext ctx, AppUser user)
        => Scope.Mailboxes(db.MailboxSet, db, ctx).Where(m => m.Owner == user).OrderByDescending(m => m.IsDefault).ThenBy(m => m.Name);

    public static bool NeedsMicrosoft(AppDatabase db, IBusinessContext ctx, AppUser user)
        => user != null && Scope.Mailboxes(db.MailboxSet, db, ctx).Any(m => m.Owner == user && m.EmailProvider == EmailProvider.Outlook) && !MicrosoftOAuthService.IsConnected(user);

    public static string Name(Mailbox m)
        => (m?.Name ?? "") + (m != null && m.IsDefault ? " (" + App.Translations.Mail.BoxMarkDefault + ")" : "") + (m != null && m.Archived ? " (" + App.Translations.Mail.BoxMarkArchived + ")" : "");

    public static string Kind(Mailbox m) => MailAccount.FromMailbox(m).IsOutlook ? "Microsoft 365" : "SMTP / IMAP";

    public static string Products(Mailbox m)
    {
        var names = string.Join(", ", (m?.Products ?? new System.Collections.Generic.List<Product>()).Select(p => p.Name));
        return names.Length == 0 ? App.Translations.Mail.BoxDefaultOnly : names;
    }

    public static string Sends(Mailbox m) => Flag(MailAccount.FromMailbox(m).CanSend);

    public static string Reads(Mailbox m) => m.ReadInbound ? Flag(MailAccount.FromMailbox(m).CanRead) : App.Translations.Mail.BoxReadOff;

    public static string LastRead(Mailbox m) => LastRead(m?.LastProblem, m?.LastSync);

    public static string SendsLine(Mailbox m)
    {
        var account = MailAccount.FromMailbox(m);
        return Flag(account.CanSend) + " " + (account.IsOutlook ? Texts.Format(App.Translations.Mail.BoxThroughM365, m.Owner?.Name ?? "") : App.Translations.Mail.BoxOverSmtp);
    }

    public static string ReadsLine(Mailbox m)
        => m.ReadInbound
            ? Flag(MailAccount.FromMailbox(m).CanRead) + " " + App.Translations.Mail.BoxReadsInbox
            : App.Translations.Mail.BoxOff;

    public static string MicrosoftProblem(Mailbox m)
        => m != null && MailAccount.FromMailbox(m).IsOutlook && !MicrosoftOAuthService.IsConnected(m.Owner)
            ? MicrosoftOAuthService.WhyNotConnected(m.Owner)
            : null;

    public static string History(AppDatabase db, Mailbox m)
    {
        var sent = db.AppUserEmailHistorySet.Count(h => h.SourceMailbox == m && h.Folder == SmtpUtils.SmtpMailer.SentFolder);
        var read = db.AppUserEmailHistorySet.Count(h => h.SourceMailbox == m && h.Folder != SmtpUtils.SmtpMailer.SentFolder);
        return History(sent, read, ImapEmailService.HistoryRetentionDays);
    }

    internal static string Flag(bool ok) => ok ? "✓" : "✗ " + App.Translations.Mail.BoxNotConfigured;

    internal static string LastRead(DateTime? lastProblem, DateTime? lastSync)
    {
        if (lastProblem != null && (lastSync == null || lastProblem > lastSync))
            return Texts.Format(App.Translations.Mail.BoxFailed, $"{lastProblem:d. M. HH:mm}");
        return lastSync == null ? App.Translations.Mail.BoxNever : $"{lastSync:d. M. HH:mm}";
    }

    internal static string History(int sent, int read, int keptDays) => Texts.Format(App.Translations.Mail.BoxHistory, sent, read, keptDays);
}
