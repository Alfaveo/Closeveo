using System;
using System.Collections.Generic;
using System.Linq;
using MailKit.Net.Smtp;
using MimeKit;
using MimeKit.Text;
namespace Closeveo.SmtpUtils;

    internal sealed class MailSendException : Exception
    {
        public MailSendException(string message, Exception inner, bool isTransient) : base(message, inner)
        {
            IsTransient = isTransient;
        }

        public bool IsTransient { get; }
    }

    internal class SmtpMailer
    {

        public const int SendTimeoutMs = 30_000;

        private readonly bool isEnabled;
        private readonly string smtpServer;
        private readonly int smtpPort;
        private readonly string account;
        private readonly string password;
        private readonly string email;
        private readonly string defaultDisplayName;

        private readonly MailAccount mailAccount;

        public static SmtpMailer Default
        {
            get
            {
                var s = TenantConfig.AmbientSmtp();
                return new SmtpMailer(s.Enabled, s.Server, s.Port, s.Login, s.Password, s.Email, s.DisplayName);
            }
        }

        public SmtpMailer(string smtpServer, int smtpPort, string account, string password, string defaultDisplayName = null) : this(true, smtpServer, smtpPort, account, password, account, defaultDisplayName) { }

        public static SmtpMailer ForAccount(MailAccount mailAccount)
        {
            if (mailAccount == null)
                throw new ArgumentNullException(nameof(mailAccount));
            return new SmtpMailer(true, mailAccount.SmtpServer, mailAccount.SmtpPort, mailAccount.SmtpLogin, mailAccount.SmtpPassword,
                string.IsNullOrWhiteSpace(mailAccount.Email) ? mailAccount.SmtpLogin : mailAccount.Email, mailAccount.DisplayName,
                mailAccount);
        }

        private SmtpMailer(bool isEnabled, string smtpServer, int smtpPort, string account, string password, string email, string defaultDisplayName = null, MailAccount mailAccount = null)
        {
            this.isEnabled = isEnabled; this.smtpServer = smtpServer; this.smtpPort = smtpPort; this.account = account; this.password = password; this.email = email; this.defaultDisplayName = defaultDisplayName; this.mailAccount = mailAccount;
        }

        public string SendHtmlEmailApp(string recipient, string subject, string htmlContent) { return SendInternal(new[] { recipient }, subject, htmlContent, true); }

        public EmailBuilder NewAppEmail() { return new EmailBuilder(this); }

        public const string SentFolder = "Sent";

        public const string IncomingFolder = "Incoming";

        internal sealed class OutboxContext
        {
            public AppDatabase Db;
            public AppUser Mailbox;
            public Activity Activity;
            public MailAccount Account;
        }

        private string SendInternal(IEnumerable<string> recipients, string subject, string content, bool isHtml, IEnumerable<EmailAttachment> attachments = null, string customSender = null, string displayName = null, string replyTo = null, string inReplyTo = null, string references = null, OutboxContext outboxOverride = null, IEnumerable<string> cc = null)
        {

            var to = (recipients ?? Enumerable.Empty<string>()).ToList();
            var copy = (cc ?? Enumerable.Empty<string>()).ToList();
            var files = (attachments ?? Enumerable.Empty<EmailAttachment>()).ToList();
            var recordTo = outboxOverride;
            var sendingAccount = recordTo?.Account ?? this.mailAccount;
            if (recordTo != null && recordTo.Account == null && sendingAccount != null)
                recordTo.Account = sendingAccount;

            if (!this.isEnabled) return null;
            attachments = files;

            to = OutgoingEmailOverride.Apply(to, "To", subject);

            if (copy.Count > 0)
                copy = OutgoingEmailOverride.Apply(copy, "Cc", subject);

            try
            {
                using (var client = new SmtpClient())
                {

                    client.Timeout = SendTimeoutMs;

                    var message = new MimeMessage();
                    var fromEmail = customSender ?? this.email;
                    var finalDisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : (!string.IsNullOrWhiteSpace(this.defaultDisplayName) ? this.defaultDisplayName : fromEmail);
                    message.From.Add(new MailboxAddress(finalDisplayName, fromEmail));
                    foreach (var recipient in to) message.To.Add(MailboxAddress.Parse(recipient));
                    foreach (var recipient in copy) message.Cc.Add(MailboxAddress.Parse(recipient));

                    if (!string.IsNullOrWhiteSpace(replyTo)) message.ReplyTo.Add(MailboxAddress.Parse(replyTo));
                    message.Subject = subject;
                    if (!string.IsNullOrWhiteSpace(inReplyTo)) message.InReplyTo = inReplyTo;
                    if (!string.IsNullOrWhiteSpace(references)) foreach (var id in references.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)) message.References.Add(id);

                    var bodyBuilder = new BodyBuilder();
                    if (isHtml) bodyBuilder.HtmlBody = content; else bodyBuilder.TextBody = content;
                    foreach (var a in attachments) bodyBuilder.Attachments.Add(a.FileName, a.ContentProvider());
                    message.Body = bodyBuilder.ToMessageBody();

                    OutgoingEmailOverride.Apply(message);

                    if (sendingAccount != null && sendingAccount.IsOutlook)
                    {

                        if (recordTo?.Db == null)
                            throw new MailSendException($"{sendingAccount.Source} is an Outlook mailbox; sending from it needs RecordAsOutgoing (a database context for the Microsoft token).", null, isTransient: false);
                        GraphMail.SendMime(recordTo.Db, sendingAccount, message);
                    }
                    else
                    {
                        client.Connect(smtpServer, smtpPort); client.Authenticate(account, password); client.Send(message); client.Disconnect(true);
                    }
                    RecordOutgoing(recordTo, message.MessageId, fromEmail, to, subject, isHtml, files.Count, inReplyTo, references, copy);
                    CopyToSentFolder(recordTo, message);
                    return message.MessageId;
                }
            }

            catch (OutgoingEmailOverrideException e) { throw new MailSendException(e.Message, e, isTransient: false); }
            catch (MailSendException) { throw; }
            catch (GraphMail.GraphMailException e) { throw new MailSendException($"Microsoft 365 refused the message: {e.Message}", e, isTransient: e.IsTransient); }
            catch (MimeKit.ParseException e) { throw new MailSendException("Invalid e-mail address among the sender or the recipients.", e, isTransient: false); }
            catch (MailKit.Security.AuthenticationException e) { throw new MailSendException("Invalid SMTP login or password.", e, isTransient: false); }

            catch (MailKit.Net.Smtp.SmtpCommandException e) { throw new MailSendException("SMTP server rejected the request.", e, isTransient: (int)e.StatusCode >= 400 && (int)e.StatusCode < 500); }
            catch (MailKit.Net.Smtp.SmtpProtocolException e) { throw new MailSendException("SMTP protocol error occurred.", e, isTransient: true); }
            catch (System.Net.Sockets.SocketException e) { throw new MailSendException("Cannot connect to SMTP server.", e, isTransient: true); }
            catch (System.TimeoutException e) { throw new MailSendException("The SMTP server did not answer in time.", e, isTransient: true); }

            catch (Exception e) { throw new MailSendException("Failed to send email.", e, isTransient: true); }
        }

        private void CopyToSentFolder(OutboxContext outbox, MimeMessage message)
        {
            if (outbox == null || outbox.Mailbox == null || outbox.Account == null)
                return;

            var sentFrom = outbox.Account;
            if (sentFrom.IsOutlook)
                return;

            try
            {
                ImapEmailService.AppendToSentFolder(sentFrom, message, this.smtpServer);
            }
            catch (Exception ex)
            {
                App.Log.Warning($"SmtpMailer: '{message.Subject}' was sent but could not be copied to the Sent folder ({ex.Message}).");
            }
        }

        internal static void RecordOutgoing(OutboxContext outbox, string messageId, string fromEmail,
            IEnumerable<string> recipients, string subject, bool isHtml, int attachmentCount,
            string inReplyTo, string references, IEnumerable<string> cc = null)
        {

            if (outbox == null || outbox.Db == null || outbox.Mailbox == null)
                return;

            var sourceMailbox = outbox.Account?.Mailbox;
            if (sourceMailbox == null)
            {
                App.Log.Debug($"SmtpMailer: '{subject}' was sent without a mailbox, so it is not recorded in the e-mail history.");
                return;
            }

            try
            {
                var row = outbox.Db.AppUserEmailHistorySet.Add(new AppUserEmailHistory
                {

                    Date = DateTime.Now,
                    MessageId = messageId ?? "",
                    Subject = subject ?? "",
                    From = fromEmail ?? "",
                    To = string.Join(", ", recipients ?? Enumerable.Empty<string>()),
                    Cc = string.Join(", ", cc ?? Enumerable.Empty<string>()),
                    Mailbox = fromEmail ?? "",
                    Folder = SentFolder,
                    User = outbox.Mailbox,
                    Provider = outbox.Account != null && outbox.Account.IsOutlook ? EmailProvider.Outlook : EmailProvider.Smtp,
                    ContentType = isHtml ? "text/html" : "text/plain",
                    HasAttachments = attachmentCount > 0,
                    InReplyTo = inReplyTo ?? "",
                    References = references ?? "",

                });

                row.SourceMailbox = sourceMailbox;
                row.Mailbox = sourceMailbox.Name;
                if (outbox.Activity != null)
                    row.ParsedActivity = outbox.Activity;

                outbox.Db.SaveChanges();
            }
            catch (Exception ex)
            {
                App.Log.Warning($"SmtpMailer: '{subject}' was sent to "
                    + $"{string.Join(", ", recipients ?? Enumerable.Empty<string>())} but could not be recorded "
                    + $"in the e-mail history ({ex.Message}).");
            }
        }

        public class EmailBuilder
        {
            private string displayName = null, subject = null, content = null, sender = null, replyTo = null, inReplyTo = null, references = null; private bool contentIsHtml = false;
            private OutboxContext outbox = null;
            private readonly List<string> recipients = new List<string>(); private readonly List<EmailAttachment> attachments = new List<EmailAttachment>(); private readonly SmtpMailer mailer;
            private readonly List<string> cc = new List<string>();
            public EmailBuilder(SmtpMailer mailer) { this.mailer = mailer; }

            public EmailBuilder AddRecipient(string recipient) { recipients.Add(recipient); return this; }
            public EmailBuilder AddRecipients(IEnumerable<string> recipients) { this.recipients.AddRange(recipients); return this; }
            public EmailBuilder AddCc(IEnumerable<string> addresses) { cc.AddRange(addresses ?? Enumerable.Empty<string>()); return this; }
            public EmailBuilder SetSender(string senderEmail) { sender = senderEmail; return this; }
            public EmailBuilder SetReplyTo(string replyToEmail) { replyTo = replyToEmail; return this; }
            public EmailBuilder SetInReplyTo(string messageId) { inReplyTo = messageId; return this; }
            public EmailBuilder SetReferences(string spaceDelimitedMessageIds) { references = spaceDelimitedMessageIds; return this; }
            public EmailBuilder SetSubject(string subject) { this.subject = subject; return this; }
            public EmailBuilder SetDisplayName(string displayName) { this.displayName = displayName; return this; }
            public EmailBuilder SetPlainContent(string content) { this.content = content; contentIsHtml = false; return this; }
            public EmailBuilder SetHtmlContent(string content) { this.content = content; contentIsHtml = true; return this; }

            public EmailBuilder RecordAsOutgoing(AppDatabase db, AppUser mailboxOwner, Activity activity = null)
            {
                outbox = new OutboxContext { Db = db, Mailbox = mailboxOwner, Activity = activity };
                return this;
            }

            public EmailBuilder RecordAsOutgoing(AppDatabase db, MailAccount mailAccount, Activity activity = null)
            {
                outbox = new OutboxContext { Db = db, Mailbox = mailAccount?.Owner, Activity = activity, Account = mailAccount };
                return this;
            }

            public EmailBuilder AddAttachments(IEnumerable<IDocument> documents) { foreach (var d in documents) AddAttachment(d); return this; }
            public EmailBuilder AddAttachments(IEnumerable<IDocumentRevision> documents) { foreach (var d in documents) AddAttachment(d); return this; }
            public EmailBuilder AddAttachment(IDocument document) { return AddAttachment(document.GetLatestRevision()); }

            public EmailBuilder AddAttachment(IDocumentRevision documentRev)
            {
                if (documentRev == null) return this;
                attachments.Add(new EmailAttachment() { FileName = documentRev.FileName, ContentProvider = () => documentRev.Content }); return this;
            }

            public string Send()
            {
                var messageId = mailer.SendInternal(recipients, subject, content, contentIsHtml, attachments, sender, displayName, replyTo, inReplyTo, references, outbox, cc);

                App.Log.Debug(
                    $"Email send: recipients: {string.Join(", ", recipients)}, cc: {string.Join(", ", cc)}, displayName: {displayName}, "
                    + $"sender: {sender}, subject: {subject}, contentIsHtml: {contentIsHtml}, attachments: {attachments.Count}",
                    content);
                return messageId;
            }
        }

        protected class EmailAttachment
        {
            public Func<byte[]> ContentProvider { get; set; }
            public string FileName { get; set; }
        }
    }
