namespace Closeveo;

using System;

public sealed class MailAccount
{
    public string Name;
    public string Email;
    public string DisplayName;
    public bool IsOutlook;

    public string SmtpServer;
    public int SmtpPort;
    public string SmtpLogin;
    public string SmtpPassword;

    public string ImapServer;
    public int ImapPort;
    public string ImapLogin;
    public string ImapPassword;

    public string Signature;
    public AppUser Owner;
    public Mailbox Mailbox;

    public string Source => $"mailbox '{Mailbox?.Name ?? Name}' ({Email})";

    public bool CanSend => IsOutlook
        ? Owner != null && MicrosoftOAuthService.IsConnected(Owner)
        : !string.IsNullOrWhiteSpace(SmtpServer) && !string.IsNullOrWhiteSpace(SmtpLogin)
          && !string.IsNullOrWhiteSpace(SmtpPassword) && SmtpPort > 0;

    public bool CanRead => IsOutlook
        ? Owner != null && MicrosoftOAuthService.IsConnected(Owner)
        : !string.IsNullOrWhiteSpace(ImapServer) && !string.IsNullOrWhiteSpace(ImapLogin)
          && !string.IsNullOrWhiteSpace(ImapPassword) && ImapPort > 0;

    public static MailAccount FromMailbox(Mailbox m)
    {
        if (m == null)
            return null;
        var smtpPort = m.SmtpPort > int.MaxValue ? 0 : (int)m.SmtpPort;
        var imapPort = m.ImapPort > int.MaxValue ? 0 : (int)m.ImapPort;
        return new MailAccount
        {
            Name = m.Name,
            Email = string.IsNullOrWhiteSpace(m.Email) ? m.SmtpLogin : m.Email.Trim(),
            DisplayName = m.DisplayName,
            IsOutlook = m?.EmailProvider == EmailProvider.Outlook,
            SmtpServer = m.SmtpServer,
            SmtpPort = smtpPort,
            SmtpLogin = m.SmtpLogin,
            SmtpPassword = m.SmtpPassword,
            ImapServer = m.ImapServer,
            ImapPort = imapPort,
            ImapLogin = m.ImapLogin,
            ImapPassword = m.ImapPassword,
            Signature = m.Signature,
            Owner = m.Owner,
            Mailbox = m,
        };
    }
}
