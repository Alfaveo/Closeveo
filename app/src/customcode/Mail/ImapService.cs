namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using MimeKit;
using MailKit.Net.Imap;
using MailKit;
using MailKit.Search;
using MailKit.Security;

public class ImapEmailService
{
    public class EmailMetadata
    {
        public string MessageId { get; set; }
        public string Subject { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public string Cc { get; set; }
        public string Bcc { get; set; }
        public string References { get; set; }
        public string InReplyTo { get; set; }
        public string DkimSignature { get; set; }
        public string ContentType { get; set; }
        public string UserAgent { get; set; }

        public DateTime Date { get; set; }
        public string ImapUid { get; set; }
    }

    public const int SyncWindowDays = 4;

    public const int MaxSyncWindowDays = 30;

    public const int HistoryRetentionDays = SyncWindowDays + 2;

    public static int SyncWindowDaysFor(DateTime? lastKnownMessage)
    {
        if (lastKnownMessage == null)
            return SyncWindowDays;

        var behind = (int)Math.Ceiling((DateTime.Now - lastKnownMessage.Value).TotalDays) + 1;
        return Math.Max(SyncWindowDays, Math.Min(behind, MaxSyncWindowDays));
    }

    public static bool IsUserError(Exception ex) =>
        ex is MailKit.Security.AuthenticationException or
              MailKit.Security.SslHandshakeException or
              TimeoutException or
              System.Net.Sockets.SocketException;

    public static string GetErrorMessage(Exception ex) => ex switch
    {
        MailKit.Security.AuthenticationException => "Authentication failed",
        MailKit.Security.SslHandshakeException => "SSL/TLS error",
        TimeoutException => "Server not responding",
        System.Net.Sockets.SocketException => "Cannot connect to server",
        _ => "Unexpected error"
    };

    public static void LogError(string context, MailAccount account, Exception ex)
    {
        var msg = $"{context}: {GetErrorMessage(ex)} (mailbox: {account?.ImapLogin})";
        if (IsUserError(ex))
            App.Log.Warning(msg);
        else
            App.Log.Error(msg);
    }

    private static string CleanHeader(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return value.Trim().Trim('<', '>', '"').Trim();
    }

    private static string FormatAddressList(InternetAddressList list)
    {
        if (list == null || list.Count == 0)
            return string.Empty;

        var parts = new List<string>();

        foreach (var addr in list)
        {
            if (addr is MailboxAddress mb)
                parts.Add(mb.Address);
            else if (addr is GroupAddress group)
                parts.AddRange(group.Members.OfType<MailboxAddress>().Select(m => m.Address));
        }

        return string.Join(", ", parts);
    }

    private static bool ImapBlocked()
    {
        return System.Environment.GetEnvironmentVariable("JV_BLOCK_OUTBOUND_EMAIL") == "true"
            || System.Environment.GetEnvironmentVariable("JV_BLOCK_IMAP") == "true";
    }

    public const string LocalStubVariable = "JV_IMAP_STUB";

    internal static (string Host, int Port)? ParseLocalStub(string value)
    {
        var v = (value ?? "").Trim();
        var colon = v.LastIndexOf(':');
        if (colon <= 0)
            return null;
        if (!int.TryParse(v.Substring(colon + 1), out var port) || port <= 0 || port > 65535)
            return null;
        if (!System.Net.IPAddress.TryParse(v.Substring(0, colon), out var ip) || !System.Net.IPAddress.IsLoopback(ip))
            return null;
        return (ip.ToString(), port);
    }

    private static (string Host, int Port)? LocalStub()
        => ParseLocalStub(System.Environment.GetEnvironmentVariable(LocalStubVariable));

    private static ImapClient CreateConnectedClient(MailAccount account, int timeoutMs = 10_000)
    {
        var stub = LocalStub();

        if (stub == null && ImapBlocked())
            throw new Exception("IMAP is blocked in this local run (JV_BLOCK_IMAP / JV_BLOCK_OUTBOUND_EMAIL) — user mailboxes are real.");

        var port = account.ImapPort;
        if (stub == null && port <= 0)
            throw new Exception($"Invalid IMAP port value '{account.ImapPort}' for {account.Source}");

        var client = new ImapClient();
        client.Timeout = timeoutMs;
        try
        {
            if (stub != null)
            {
                client.Connect(stub.Value.Host, stub.Value.Port, SecureSocketOptions.None);
                client.Authenticate(account.ImapLogin, "stub");
            }
            else
            {
                client.Connect(account.ImapServer, port, SecureSocketOptions.SslOnConnect);
                client.Authenticate(account.ImapLogin, account.ImapPassword);
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static void DisconnectClient(ImapClient client, string logContext)
    {
        try { client?.Disconnect(true); }
        catch (Exception ex) { App.Log.Error($"{logContext}: disconnect error — {ex.Message}"); }

        client?.Dispose();
    }

    public const int AppendTimeoutMs = 30_000;

    private static readonly HashSet<string> SentFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Sent", "Sent Items", "Sent Mail", "Sent Messages",
        "Odeslaná pošta", "Odeslaná posta", "Odeslané", "Odeslane",
    };

    private static readonly string[] SelfFilingSmtpHosts = { "gmail.com", "googlemail.com" };

    private static bool IsSelfFilingHost(string smtpServer)
    {
        if (string.IsNullOrWhiteSpace(smtpServer))
            return false;

        foreach (var host in SelfFilingSmtpHosts)
        {
            if (smtpServer.IndexOf(host, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                App.Log.Info($"IMAP Sent copy: '{smtpServer}' files sent mail itself, skipping the copy.");
                return true;
            }
        }

        return false;
    }

    private static IMailFolder ResolveSentFolder(ImapClient client)
    {

        if (client.Capabilities.HasFlag(ImapCapabilities.SpecialUse) || client.Capabilities.HasFlag(ImapCapabilities.XList))
        {
            try
            {
                var special = client.GetFolder(SpecialFolder.Sent);
                if (special != null)
                    return special;
            }
            catch (Exception ex)
            {
                App.Log.Warning($"IMAP Sent copy: the server advertises SPECIAL-USE but named no Sent folder ({ex.Message}), falling back to the known names.");
            }
        }

        if (client.PersonalNamespaces.Count == 0)
            return null;

        var root = client.GetFolder(client.PersonalNamespaces[0]);
        foreach (var folder in root.GetSubfolders(false))
        {
            if (SentFolderNames.Contains(folder.Name))
                return folder;
        }

        return null;
    }

    public static bool AppendToSentFolder(MailAccount account, MimeMessage message, string smtpServer)
    {
        if (account == null || message == null)
            return false;

        if (ImapBlocked())
            return false;

        if (account.IsOutlook || !account.CanRead)
        {
            App.Log.Info($"IMAP Sent copy: {account.Source} has no IMAP access configured, the sent message is not copied anywhere.");
            return false;
        }

        if (IsSelfFilingHost(smtpServer))
            return false;

        ImapClient client = null;

        try
        {
            client = CreateConnectedClient(account, AppendTimeoutMs);

            var sent = ResolveSentFolder(client);
            if (sent == null)
            {
                App.Log.Warning($"IMAP Sent copy: no Sent folder found in the mailbox of {account.ImapLogin} - the message was sent but will not appear in the folder.");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(message.MessageId))
            {
                try
                {
                    sent.Open(FolderAccess.ReadOnly);

                    if (sent.Search(SearchQuery.HeaderContains("Message-Id", message.MessageId)).Count > 0)
                    {
                        App.Log.Info($"IMAP Sent copy: {account.ImapLogin} - the server had already filed {message.MessageId} itself.");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    App.Log.Warning($"IMAP Sent copy: cannot check '{sent.FullName}' for {message.MessageId} ({ex.Message}), appending anyway.");
                }
            }

            sent.Append(message, MessageFlags.Seen, message.Date);
            App.Log.Info($"IMAP Sent copy: {account.ImapLogin} - {message.MessageId} written to '{sent.FullName}'.");
            return true;
        }
        catch (Exception ex)
        {
            LogError("IMAP Sent copy failed", account, ex);
            return false;
        }
        finally
        {
            DisconnectClient(client, "IMAP Sent copy");
        }
    }

    public class IncomingEmailBody
    {
        public string Header { get; set; }
        public string Body { get; set; }
        public string Full => Header + Body;
    }

    public class IncomingMessage
    {
        public IncomingEmailBody Body { get; set; }
        public List<IncomingAttachment> Attachments { get; set; } = new List<IncomingAttachment>();
    }

    public static IncomingMessage FetchMessage(MailAccount account, EmailMetadata meta)
    {
        var message = GetMessage(account, meta?.ImapUid, "IMAP message fetch");
        if (message == null)
            return null;

        List<IncomingAttachment> attachments;
        try
        {
            attachments = ReadAttachments(message, meta.ImapUid);
        }
        catch (Exception ex)
        {

            App.Log.Error($"IMAP message fetch: cannot decode the attachments of UID {meta.ImapUid} — {ex.Message}");
            attachments = new List<IncomingAttachment>();
        }

        return new IncomingMessage
        {
            Body = BuildIncomingBody(meta, ReadBodyText(message)),
            Attachments = attachments,
        };
    }

    private static MimeMessage GetMessage(MailAccount account, string imapUid, string logContext)
    {
        if (!uint.TryParse(imapUid, out var rawUid))
        {
            App.Log.Error($"{logContext} failed: invalid UID '{imapUid}' for {account?.Source}");
            return null;
        }

        ImapClient client = null;

        try
        {
            client = CreateConnectedClient(account);

            var inbox = client.Inbox;
            inbox.Open(FolderAccess.ReadOnly);

            return inbox.GetMessage(new UniqueId(rawUid));
        }
        catch (Exception ex)
        {
            LogError($"{logContext} failed (UID {imapUid})", account, ex);
            return null;
        }
        finally
        {
            DisconnectClient(client, logContext);
        }
    }

    private static string ReadBodyText(MimeMessage message)
    {
        var html = message.HtmlBody;
        var plain = message.TextBody;

        return !string.IsNullOrEmpty(html) ? html : (plain ?? string.Empty);
    }

    internal static IncomingEmailBody BuildIncomingBody(EmailMetadata meta, string body)
    {
        var sentDate = meta.Date != DateTime.MinValue
            ? meta.Date.ToLocalTime().ToString("dddd d. MMMM yyyy HH:mm", new System.Globalization.CultureInfo("en-US"))
            : string.Empty;

        bool isHtml = body.TrimStart().StartsWith("<");
        var htmlBody = isHtml ? body : $"<pre>{System.Net.WebUtility.HtmlEncode(body)}</pre>";

        var header =
            $"<br>" +
            $"<hr style=\"display:inline-block;width:98%\">" +
            $"<div dir=\"ltr\">" +
            $"<font face=\"Calibri, sans-serif\" style=\"font-size:11pt\" color=\"#000000\">" +
            $"<strong>Od:</strong> {System.Net.WebUtility.HtmlEncode(meta.From)}<br>" +
            $"<strong>Sent:</strong> {sentDate}<br>" +
            $"<strong>Komu:</strong> {System.Net.WebUtility.HtmlEncode(meta.To)}<br>" +
            $"<strong>Subject:</strong> {System.Net.WebUtility.HtmlEncode(meta.Subject)}" +
            $"</font>" +
            $"<div>&nbsp;<br></div>" +
            $"</div>";

        return new IncomingEmailBody { Header = header, Body = htmlBody };
    }

    public class IncomingAttachment
    {
        public string FileName { get; set; } = "";
        public byte[] Content { get; set; } = Array.Empty<byte>();
    }

    public static List<IncomingAttachment> FetchAttachments(MailAccount account, string imapUid)
    {
        var message = GetMessage(account, imapUid, "IMAP attachments");
        if (message == null)
            return new List<IncomingAttachment>();

        try
        {
            return ReadAttachments(message, imapUid);
        }
        catch (Exception ex)
        {
            App.Log.Error($"IMAP attachments: cannot decode the attachments of message UID {imapUid} — {ex.Message}");
            return new List<IncomingAttachment>();
        }
    }

    private static List<IncomingAttachment> ReadAttachments(MimeMessage message, string imapUid)
    {
        var result = new List<IncomingAttachment>();

        foreach (var entity in message.Attachments)
        {
            if (entity is not MimePart part)
                continue;

            var name = part.FileName;
            if (string.IsNullOrWhiteSpace(name))
                name = "priloha";

            using var stream = new MemoryStream();
            part.Content.DecodeTo(stream);

            result.Add(new IncomingAttachment { FileName = name, Content = stream.ToArray() });
        }

        if (result.Count > 0)
            App.Log.Info($"IMAP attachments: message UID {imapUid} carries {result.Count} attachment(s).");

        return result;
    }

    public List<EmailMetadata> FetchInboxLast4Days(MailAccount account, int days = SyncWindowDays)
    {
        var emails = new List<EmailMetadata>();

        if (ImapBlocked() && LocalStub() == null)
            return emails;

        ImapClient client = null;

        try
        {
            client = CreateConnectedClient(account);

            var inbox = client.Inbox;
            inbox.Open(FolderAccess.ReadOnly);

            var windowDays = Math.Max(1, Math.Min(days, MaxSyncWindowDays));
            if (windowDays > SyncWindowDays)
                App.Log.Info($"IMAP sync: {account.ImapLogin} has fallen behind — widening the window to {windowDays} days.");

            var sinceDate = DateTime.UtcNow.AddDays(-windowDays);

            IList<UniqueId> uids;
            try
            {

                uids = inbox.Search(SearchQuery.DeliveredAfter(sinceDate));
            }
            catch (Exception ex)
            {
                App.Log.Error($"IMAP sync failed: search error for {account.ImapLogin} — {ex.Message}");
                throw;
            }

            if (uids.Count == 0)
                return emails;

            IList<IMessageSummary> summaries;
            try
            {
                summaries = inbox.Fetch(
                    uids,
                    MessageSummaryItems.Envelope |
                    MessageSummaryItems.UniqueId |
                    MessageSummaryItems.References,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "In-Reply-To",
                        "DKIM-Signature",
                        "Content-Type",
                        "User-Agent"
                    }
                );
            }
            catch (Exception ex)
            {

                App.Log.Error($"IMAP sync failed: fetch error for {account.ImapLogin} — {ex.Message}");
                throw;
            }

            foreach (var summary in summaries)
            {
                try
                {
                    var metadata = new EmailMetadata
                    {
                        MessageId = summary.Envelope?.MessageId,
                        Subject = summary.Envelope?.Subject,
                        From = FormatAddressList(summary.Envelope?.From),
                        To = FormatAddressList(summary.Envelope?.To),
                        Cc = FormatAddressList(summary.Envelope?.Cc),
                        Bcc = FormatAddressList(summary.Envelope?.Bcc),
                        References = summary.References != null
                            ? string.Join(" ", summary.References)
                            : string.Empty,
                        InReplyTo = CleanHeader(summary.Headers?["In-Reply-To"]),
                        DkimSignature = summary.Headers?["DKIM-Signature"] ?? string.Empty,
                        ContentType = summary.Headers?["Content-Type"] ?? string.Empty,
                        UserAgent = summary.Headers?["User-Agent"] ?? string.Empty,

                        Date = summary.Envelope?.Date?.UtcDateTime ?? DateTime.MinValue,
                        ImapUid = summary.UniqueId.Id.ToString()
                    };

                    emails.Add(metadata);
                }
                catch (Exception ex)
                {
                    App.Log.Error($"IMAP sync failed: error parsing message UID {summary.UniqueId} — {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            LogError("IMAP sync failed", account, ex);
            throw;
        }
        finally
        {
            DisconnectClient(client, "IMAP sync");
        }

        return emails;
    }
}
