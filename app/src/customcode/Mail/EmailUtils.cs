namespace Closeveo;

using System;

public static class EmailUtils
{

    internal static void MaterializeIncomingMailAttachments(AppDatabase db, Activity activity)
    {
        if (activity == null || activity.Type != ActivityType.IncomingEmail)
            return;

        var deal = activity.Deal;
        if (deal == null)
            return;

        if (db.AttachmentSet.Any(a => a.Activity == activity))
            return;

        var history = db.AppUserEmailHistorySet
            .Where(h => h.ParsedActivity == activity)
            .ToList()
            .FirstOrDefault(h => h.Folder != SmtpUtils.SmtpMailer.SentFolder);

        if (history == null || string.IsNullOrWhiteSpace(history.ImapUid))
            return;

        var mailboxUser = history.User;
        if (mailboxUser == null)
            return;

        var mailbox = history.SourceMailbox
            ?? MailboxUtils.MailboxesOf(db, mailboxUser).FirstOrDefault(m => m.ReadInbound);
        if (mailbox == null)
            return;
        var account = MailAccount.FromMailbox(mailbox);

        System.Collections.Generic.List<ImapEmailService.IncomingAttachment> attachments;
        try
        {
            attachments = MailInbox.FetchAttachments(db, account, history.ImapUid);
        }
        catch (Exception ex)
        {

            App.Log.Warning($"MaterializeIncomingMailAttachments: failed to download attachments of mail '{activity.Name}' "
                + $"({ex.Message}).");
            return;
        }

        var saved = SaveIncomingAttachments(db, activity, deal, attachments, "MaterializeIncomingMailAttachments");

        if (saved > 0)
            App.Log.Info($"MaterializeIncomingMailAttachments: '{activity.Name}' — {saved} attachments "
                + "materialized after the deal was filled in.");
    }

    internal static int SaveIncomingAttachments(AppDatabase db, Activity activity, Deal deal,
        System.Collections.Generic.IEnumerable<ImapEmailService.IncomingAttachment> attachments, string logContext)
    {
        if (activity == null || deal == null || attachments == null)
            return 0;

        var saved = 0;
        foreach (var incoming in attachments)
        {
            try
            {
                var row = db.AttachmentSet.Add(new Attachment
                {
                    Name = incoming.FileName,
                    Deal = deal,
                    Activity = activity,
                });
                db.SaveChanges();

                row.File.AddRevision(incoming.FileName, incoming.Content);
                db.SaveChanges();
                saved++;
            }
            catch (Exception attEx)
            {
                App.Log.Error($"{logContext}: failed to save attachment '{incoming.FileName}'", attEx);
            }
        }

        return saved;
    }

    internal sealed class IncomingSender
    {
        public string Address;
        public Contact Contact;
        public Deal Deal;

        public bool Placed;

        public bool InquiryCreated;
    }

    internal static IncomingSender ResolveIncomingSender(AppDatabase db, ImapEmailService.EmailMetadata email)
    {
        var sender = ExtractAddress(email?.From);
        if (string.IsNullOrWhiteSpace(sender))
            return null;

        var contact = TenantMatch.Contacts(db).ToList()
            .FirstOrDefault(c => string.Equals(c.Email?.Trim(), sender, StringComparison.OrdinalIgnoreCase));
        if (contact == null)
        {
            App.Log.Debug($"PullImapEmails: mail from '{sender}' belongs to no contact.");
            return null;
        }

        var deal = DealContacts.ActiveDealOf(db, contact);

        return new IncomingSender { Address = sender, Contact = contact, Deal = deal };
    }

    internal static Activity TryCreateOrphanIncomingEmail(AppDatabase db, AppUser mailboxUser,
        ImapEmailService.EmailMetadata email, ImapEmailService.IncomingEmailBody emailBody, IncomingSender sender)
    {
        if (sender == null)
            return null;

        var sentAt = email.Date.ToLocalTime();

        if (sender.Contact != null && !sender.Placed)
            sender.Deal = DealChooser.Choose(db, DealContacts.DealsOfContact(db, sender.Contact), sender.Deal,
                new DealChooser.Message
                {
                    Kind = "incoming e-mail",
                    Subject = email.Subject ?? "",
                    Text = emailBody?.Body ?? "",
                    Recipient = mailboxUser,
                    Origin = "PullImapEmails",
                });

        var activity = db.ActivitySet.Add(new Activity
        {
            Name = string.IsNullOrWhiteSpace(email.Subject) ? "(no subject)" : email.Subject,
            AssignedTo = mailboxUser,
            Type = ActivityType.IncomingEmail,
            Contact = sender.Contact,
            Deal = sender.Deal,
            PlannedTo = sentAt,
            PlannedEnd = sentAt,
            Source = ActivitySource.Email,
            ActivityState = ActivityState.NEW,
            EmailProvider = EmailProvider.Smtp,
            EmailMessageId = email.MessageId ?? "",
            EmailSentAt = sentAt,

            EmailQueued = true,
            EmailFromEmail = email.From ?? "",
            EmailToEmail = email.To ?? "",
            EmailCcEmails = email.Cc ?? "",
            EmailBodyHeader = emailBody?.Header ?? "",
            Description = emailBody?.Body ?? "",
            EmailSubject = email.Subject ?? "",
            EmailReferences = email.References ?? "",
            EmailInReplyTo = email.InReplyTo ?? "",
        });
        db.SaveChanges();

        MeetingBookingUtils.NotifyInboundOnDormantDeal(db, activity, sender.Deal);

        App.Log.Info($"PullImapEmails: orphan mail from '{sender.Address}' → activity '{activity.Name}' "
            + $"(contact {(sender.Contact?.Name ?? "-")}, deal {(sender.Deal?.Name ?? "-")}), "
            + $"owner by mailbox {mailboxUser.Name}.");
        return activity;
    }

    internal static string ExtractAddress(string from)
    {
        if (string.IsNullOrWhiteSpace(from))
            return null;

        if (MimeKit.InternetAddressList.TryParse(from, out var parsed))
        {
            var mailboxes = parsed.Mailboxes.ToList();
            if (mailboxes.Count != 1)
                return null;
            var addr = (mailboxes[0].Address ?? "").Trim();
            return IsSingleAddress(addr) ? addr : null;
        }

        var lt = from.LastIndexOf('<');
        var gt = from.LastIndexOf('>');
        var raw = lt >= 0 && gt > lt ? from.Substring(lt + 1, gt - lt - 1) : from;
        raw = raw.Trim();
        return IsSingleAddress(raw) ? raw : null;
    }

    private static bool IsSingleAddress(string addr)
    {
        if (string.IsNullOrEmpty(addr))
            return false;
        var at = addr.IndexOf('@');
        if (at <= 0 || at != addr.LastIndexOf('@') || at == addr.Length - 1)
            return false;
        foreach (var ch in addr)
            if (char.IsWhiteSpace(ch) || ch == ',' || ch == ';' || ch == '<' || ch == '>')
                return false;
        return true;
    }

    private sealed class MailboxConfig
    {
        public string Email;
        public string DisplayName;
        public string ReplyTo;
        public string Source;
        public AppUser Owner;
        public MailAccount Account;
    }

    private static MailboxConfig ResolveMailbox(AppDatabase db, Activity activity, out string error)
    {
        var account = MailboxUtils.SenderFor(db, activity, out error);
        if (account == null)
            return null;

        return new MailboxConfig
        {
            Email = account.Email,
            DisplayName = account.DisplayName,
            ReplyTo = null,
            Source = account.Source,
            Owner = account.Owner,
            Account = account,
        };
    }

    public static bool ReadyToSend(Activity activity)
        => activity != null && !activity.WaitingForPreviousActivity && !DocumentFlow.LinksToDraft(activity);

    internal static bool TryAutoSend(AppDatabase db, Activity activity)
    {
        if (activity == null || activity.Type != ActivityType.OutgoingEmail)
            return false;
        if (activity.DefaultActivity?.DefaultActivityState != ActivityState.SEND)
            return false;

        if (activity.EmailQueued || activity.EmailSentAt.HasValue
            || activity.ActivityState != ActivityState.NEW)
            return false;

        if (!ReadyToSend(activity))
        {
            App.Log.Info($"TryAutoSend: '{activity.Name}' is not sending itself yet - the text has not been "
                + "generated. It stays in NEW until the source is evaluated or the rep writes the body.");
            return false;
        }

        return SendActivityEmail(db, activity);
    }

    public static bool SendActivityEmail(
        AppDatabase db,
        Activity activity,
        string bodyOverride = null,
        string subjectOverride = null,
        string recipientOverride = null)
    {
        if (activity == null)
            return false;

        if (activity.Type != ActivityType.OutgoingEmail)
        {
            App.Log.Warning($"SendActivityEmail: '{activity.Name}' is of type "
                + $"{activity.Type?.Code ?? "-"}, not sending. A reply to incoming mail is created by "
                + "the Reply to e-mail action as a new outgoing activity.");
            return false;
        }

        if (activity.EmailQueued || db.ActivitySet.Any(a => a.Id == activity.Id && a.EmailQueued))
        {
            App.Log.Info($"SendActivityEmail: '{activity.Name}' has already been sent or queued, skipping");
            return false;
        }

        if (activity.WaitingForPreviousActivity && string.IsNullOrWhiteSpace(bodyOverride))
        {
            return Fail(db, activity, Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Mail.TextNotGeneratedYet));
        }

        if (DocumentFlow.LinksToDraft(activity))
            return Fail(db, activity, Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Documents.EmailWaitsForConfirmation));

        var outgoing = !string.IsNullOrWhiteSpace(bodyOverride) ? bodyOverride : activity.Description;
        if (EmailText.HasUnfilledDocumentLink(outgoing))
        {
            var document = DocumentFlow.DocumentOf(db, activity) ?? DocumentFlow.AdoptDealDocument(db, activity, outgoing);
            if (document == null)
                return Fail(db, activity, Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Documents.EmailLinkWithoutDocument));
            if (!DocumentFlow.IsPublished(document))
                return Fail(db, activity, Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Documents.EmailWaitsForConfirmation));
        }

        var composed = Compose(db, activity, bodyOverride, subjectOverride, recipientOverride, out var error);
        if (composed == null)
            return Fail(db, activity, error);

        activity.EmailQueued = true;
        activity.EmailToEmail = composed.Recipient;
        activity.EmailCcEmails = composed.Cc;
        activity.EmailSubject = composed.Subject ?? "";
        activity.Description = composed.Body;
        activity.ErrorMessage = "";
        db.SaveChanges();

        try
        {
            MailQueueUtils.EnqueueActivity(db, activity, composed.Recipient, composed.Subject,
                composed.Body, composed.Mailbox?.Owner);
        }
        catch (Exception ex)
        {
            activity.EmailQueued = false;
            App.Log.Error($"SendActivityEmail: '{activity.Name}' could not be queued", ex);
            return Fail(db, activity, Texts.Format(App.Translations.Mail.EMailCouldQueued, ex.Message));
        }

        return true;
    }

    private sealed class ComposedMail
    {

        public string Recipient;
        public List<string> Recipients;
        public string Cc;
        public List<string> CcRecipients;
        public string Subject;
        public string Body;
        public MailboxConfig Mailbox;
    }

    private static ComposedMail Compose(AppDatabase db, Activity activity, string bodyOverride,
        string subjectOverride, string recipientOverride, out string error)
    {
        error = null;

        var da = activity?.DefaultActivity;

        var deal = activity?.Deal;
        var contact = activity?.Contact ?? deal?.Contact;

        var recipient = !string.IsNullOrWhiteSpace(recipientOverride)
            ? recipientOverride
            : activity.EmailToEmail;

        if (string.IsNullOrWhiteSpace(recipient))
            recipient = contact?.Email ?? "";

        var body = !string.IsNullOrWhiteSpace(bodyOverride) ? bodyOverride : activity.Description;

        body = EmailText.ReviveDocumentLink(body);
        if (!string.IsNullOrWhiteSpace(body) && body.Contains("{{"))
            body = RenderEmailText(db, activity, body, "body", contact, deal);

        if (EmailText.HasUnfilledDocumentLink(body))
        {
            error = Texts.In(activity.Tenant ?? deal?.Tenant, () => App.Translations.Documents.EmailLinkWithoutDocument);
            return null;
        }

        if (WidgetGuard.ContainsWidget(body))
        {
            App.Log.Warning($"SendActivityEmail: '{activity.Name}' contained an interactive widget; removed before sending. "
                + "Fix the template — interactive widgets belong only in rep-facing scripts, not in an e-mail body.");
            body = WidgetGuard.StripWidgets(body);
        }

        var subject = !string.IsNullOrWhiteSpace(subjectOverride)
            ? subjectOverride
            : (!string.IsNullOrWhiteSpace(activity.EmailSubject) ? activity.EmailSubject : da?.EmailSubject);

        if (!string.IsNullOrWhiteSpace(subject) && subject.Contains("{{"))
            subject = RenderEmailText(db, activity, subject, "subject", contact, deal);

        var recipients = ParseRecipients(recipient, out var invalidRecipients);
        if (invalidRecipients.Count > 0)
        {
            error = $"Cannot send the e-mail: '{string.Join("', '", invalidRecipients)}' is not a valid e-mail "
                + "address. Separate several recipients with a comma or a semicolon.";
            return null;
        }

        if (recipients.Count == 0)
        {
            error = "Cannot send the e-mail: the recipient address is missing.";
            return null;
        }

        var cc = ParseRecipients(activity.EmailCcEmails, out var invalidCc);
        if (invalidCc.Count > 0)
        {
            error = $"Cannot send the e-mail: the copy (Cc) '{string.Join("', '", invalidCc)}' is not a valid "
                + "e-mail address. Separate several addresses with a comma or a semicolon.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            error = "Cannot send the e-mail: the message body is empty.";
            return null;
        }

        var mailbox = ResolveMailbox(db, activity, out var mailboxError);
        if (mailbox == null)
        {
            error = $"Cannot send the e-mail: {mailboxError}";
            return null;
        }

        var toAddresses = new HashSet<string>(recipients.Select(AddressOf), StringComparer.OrdinalIgnoreCase);
        cc = cc
            .Where(c => !toAddresses.Contains(AddressOf(c))
                && !string.Equals(AddressOf(c), mailbox.Email, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return new ComposedMail
        {
            Recipient = string.Join(", ", recipients),
            Recipients = recipients,
            Cc = string.Join(", ", cc),
            CcRecipients = cc,
            Subject = subject,
            Body = body,
            Mailbox = mailbox,
        };
    }

    public static List<string> ParseRecipients(string field, out List<string> invalid)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var inAngle = false;
        foreach (var ch in field ?? "")
        {
            if (ch == '"' && !inAngle)
                inQuotes = !inQuotes;
            else if (ch == '<' && !inQuotes)
                inAngle = true;
            else if (ch == '>' && !inQuotes)
                inAngle = false;

            if (!inQuotes && !inAngle && (ch == ',' || ch == ';' || ch == '\n'))
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(ch);
        }
        tokens.Add(current.ToString());

        var joined = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var piece = tokens[i].Trim();
            var next = i + 1 < tokens.Count ? tokens[i + 1].Trim() : "";
            var lt = next.IndexOf('<');
            if (piece.Length > 0 && !piece.Contains('@') && !piece.Contains('<') && !piece.Contains('"')
                && lt > 0 && !next.Contains('"'))
            {
                tokens[i + 1] = $"\"{piece}, {next.Substring(0, lt).Trim()}\" {next.Substring(lt)}";
                continue;
            }
            joined.Add(piece);
        }

        var candidates = joined
            .Where(t => t.Length > 0)
            .SelectMany(t => t.Contains('<') || t.Contains('"')
                ? new[] { t }
                : t.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            .ToList();

        var valid = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        invalid = new List<string>();
        foreach (var candidate in candidates)
        {
            if (!MimeKit.MailboxAddress.TryParse(candidate, out var mailbox) || !IsDeliverableAddress(mailbox.Address))
            {
                invalid.Add(candidate);
                continue;
            }

            if (seen.Add(mailbox.Address))
                valid.Add(candidate);
        }

        return valid;
    }

    private static bool IsDeliverableAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        var at = address.LastIndexOf('@');
        if (at <= 0)
            return false;

        var domain = address.Substring(at + 1);
        return domain.Contains('.') && !domain.StartsWith(".") && !domain.EndsWith(".");
    }

    private static string AddressOf(string recipient) => MimeKit.MailboxAddress.Parse(recipient).Address;

    internal static bool DeliverQueuedActivityEmail(AppDatabase db, Activity activity, MailQueue row,
        out string error, out bool isTransient)
    {
        error = null;
        isTransient = false;

        if (activity == null)
        {
            error = "The activity this e-mail belongs to no longer exists.";
            return false;
        }

        var composed = Compose(db, activity, null, null, null, out var composeError);
        if (composed == null)
        {
            error = composeError;
            return false;
        }

        var mailbox = composed.Mailbox;
        string messageId;

        try
        {
            var builder = SmtpUtils.SmtpMailer.ForAccount(mailbox.Account)
                .NewAppEmail()

                .RecordAsOutgoing(db, mailbox.Account, activity)
                .AddRecipients(composed.Recipients)
                .AddCc(composed.CcRecipients)
                .SetSender(mailbox.Email)
                .SetSubject(composed.Subject ?? "")
                .SetHtmlContent(composed.Body);

            var picked = (activity.MailAttachments ?? Enumerable.Empty<Attachment>()).ToList();
            var candidates = db.AttachmentSet
                .Where(a => a.Activity == activity)
                .ToList()
                .Concat(picked)
                .GroupBy(a => a.Id)
                .Select(g => g.First())
                .ToList();
            var attachments = candidates
                .Where(a => a.File != null && a.File.HasAnyRevision())
                .Select(a => a.File)
                .ToList();

            if (attachments.Count < candidates.Count)
                App.Log.Warning($"SendActivityEmail: '{activity.Name}' — {candidates.Count - attachments.Count} of "
                    + $"{candidates.Count} attachments have no file and are left out.");

            if (attachments.Count > 0)
            {
                builder = builder.AddAttachments(attachments);
                App.Log.Info($"SendActivityEmail: '{activity.Name}' carries {attachments.Count} attachments "
                    + $"({picked.Count} picked in Mail attachments).");
            }

            if (!string.IsNullOrWhiteSpace(mailbox.ReplyTo))
                builder = builder.SetReplyTo(mailbox.ReplyTo);

            if (!string.IsNullOrWhiteSpace(activity.EmailInReplyTo))
                builder = builder.SetInReplyTo(activity.EmailInReplyTo);

            if (!string.IsNullOrWhiteSpace(activity.EmailReferences))
                builder = builder.SetReferences(activity.EmailReferences);

            messageId = builder.Send();
        }
        catch (SmtpUtils.MailSendException ex)
        {
            error = ex.Message;
            isTransient = ex.IsTransient;
            App.Log.Error($"SendActivityEmail: sending '{activity.Name}' from {mailbox.Source} failed", ex);
            return false;
        }
        catch (Exception ex)
        {

            error = ex.Message;
            isTransient = true;
            App.Log.Error($"SendActivityEmail: sending '{activity.Name}' from {mailbox.Source} failed", ex);
            return false;
        }

        RecordSent(db, activity, mailbox, composed.Recipient, composed.Cc, composed.Subject, composed.Body, messageId);

        if (row != null)
            row.MessageId = messageId ?? "";

        App.Log.Info($"SendActivityEmail: '{activity.Name}' sent to {composed.Recipient}"
            + (composed.Cc.Length > 0 ? $" (Cc {composed.Cc})" : "") + $" from {mailbox.Email} ({mailbox.Source})");
        return true;
    }

    internal static string RenderSubjectForActivity(AppDatabase db, Activity activity, string subject,
        Contact contact)
    {
        if (string.IsNullOrWhiteSpace(subject) || !subject.Contains("{{"))
            return subject ?? "";

        return RenderEmailText(db, activity, subject, "subject", contact, activity?.Deal);
    }

    private static string RenderEmailText(AppDatabase db, Activity activity, string text, string what,
        Contact contact, Deal deal)
    {
        try
        {

            var previous = activity?.PreviousActivity;
            var document = activity?.GeneratedDocument
                ?? (previous == null ? null : db.GeneratedDocumentSet.FirstOrDefault(o => o.Activity == previous));

            var filled = DocumentFlow.FillDocumentPlaceholders(text, deal, contact, document?.DocumentNumber, document);

            return EmailText.KeepDocumentLink(filled, t => TemplateService.Render(t, activity, contact, deal));
        }
        catch (Exception ex)
        {

            App.Log.Warning($"SendActivityEmail: '{activity.Name}' — the {what} could not be rendered with the "
                + $"activity context ({ex.Message}); rendering it without context.");
            return TemplateService.Render(text);
        }
    }

    private static void RecordSent(
        AppDatabase db, Activity activity, MailboxConfig mailbox,
        string recipient, string cc, string subject, string body, string messageId)
    {
        activity.Source = ActivitySource.Email;
        activity.EmailProvider = mailbox.Account != null && mailbox.Account.IsOutlook
            ? EmailProvider.Outlook
            : EmailProvider.Smtp;

        if (activity.Mailbox == null && mailbox.Account?.Mailbox != null)
            activity.Mailbox = mailbox.Account.Mailbox;
        activity.PlannedTo = DateTime.Now;
        activity.PlannedEnd = DateTime.Now;

        if (string.IsNullOrWhiteSpace(activity.EmailThreadId))
            activity.EmailThreadId = Guid.NewGuid().ToString();

        activity.EmailMessageId = messageId ?? "";

        activity.EmailSentAt = DateTime.Now;
        activity.EmailQueued = true;

        activity.EmailFromName = mailbox.DisplayName ?? "";
        activity.EmailFromEmail = mailbox.Email ?? "";
        activity.EmailToEmail = recipient;
        activity.EmailCcEmails = cc ?? "";
        activity.EmailSubject = subject ?? "";
        activity.Description = body;

        activity.ErrorMessage = "";

        if (activity.ActivityState == ActivityState.SEND)
        {
        }
        else if (activity.CanChangeState(ActivityState.SEND))
            activity.ActivityState = ActivityState.SEND;
        else
            App.Log.Warning($"SendActivityEmail: '{activity.Name}' was sent but cannot move from {activity.ActivityState?.Code} to SEND - add the transition in the designer.");

        MarkCarriedDocumentSent(db, activity);

        db.SaveChanges();
    }

    private static void MarkCarriedDocumentSent(AppDatabase db, Activity activity)
    {
        try
        {

            var previous = activity?.PreviousActivity;
            var document = activity?.GeneratedDocument
                ?? (previous == null ? null : db.GeneratedDocumentSet.FirstOrDefault(o => o.Activity == previous));

            if (document == null || document.DocumentStatus != DocumentStatus.CONFIRMED)
                return;

            if (document.CanChangeState(DocumentStatus.SENT))
            {
                document.DocumentStatus = DocumentStatus.SENT;
                App.Log.Info($"SendActivityEmail: document '{document.DocumentNumber}' marked SENT — it left with '{activity.Name}'.");
            }
            else
                App.Log.Warning($"SendActivityEmail: document '{document.DocumentNumber}' left with '{activity.Name}' "
                    + $"but cannot move from {document.DocumentStatus?.Code} to SENT - add the transition in the designer.");

            SmartActivityEngine.OnOfferEmailSent(db, activity, document);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"SendActivityEmail: '{activity.Name}' — the carried document could not be marked SENT ({ex.Message}).");
        }
    }

    private static bool Fail(AppDatabase db, Activity activity, string message)
    {
        activity.ErrorMessage = message;
        db.SaveChanges();
        App.Log.Error($"SendActivityEmail: '{activity.Name}' — {message}");
        return false;
    }
}
