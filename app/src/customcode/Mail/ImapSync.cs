namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ImapSync
{

    public const int BackoffMinutes = 60;

    public static void Run(AppDatabase db) => Run(db, (AppUser)null);

    public static void Run(AppDatabase db, AppUser singleUser)
    {

        List<MailAccount> accounts;
        if (singleUser != null)
        {
            accounts = MailboxUtils.MailboxesOf(db, singleUser).Where(m => m.ReadInbound).Select(MailAccount.FromMailbox).ToList();
        }
        else
        {
            accounts = MailboxUtils.ReadingAccounts(db, DateTime.Now.AddMinutes(-BackoffMinutes));
        }

        foreach (var account in accounts)
            RunForAccount(db, account);

        db.SaveChanges();
    }

    public static void Run(AppDatabase db, Mailbox mailbox)
    {
        if (mailbox == null)
            return;
        TenantConfig.Warm(db);
        RunForAccount(db, MailAccount.FromMailbox(mailbox));
        db.SaveChanges();
    }

    private static void RunForAccount(AppDatabase db, MailAccount account)
    {
        if (account == null)
            return;
        var tenant = account.Mailbox?.Tenant ?? account.Mailbox?.Owner?.HomeTenant;
        if (InboundAuth.IsSuspended(db, tenant))
            return;
        if (tenant == null || !tenant.Active)
            return;

        using (TenantRun.Enter(tenant))
        using (Texts.For(tenant))
            SyncMailbox(db, account);
    }

    private static void SyncMailbox(AppDatabase db, MailAccount account)
    {
        var owner = account.Owner;
        if (owner == null)
            return;

        try
        {
            int foundEmails = 0;
            int newEmails = 0;
            int parsedEmails = 0;
            int triaged = 0;

            var syncTenant = TenantMatch.TenantOf(db);
            var inboxHistory = db.AppUserEmailHistorySet.Where(e => e.User == owner).ToList()
                .Where(e => e.Folder != SmtpUtils.SmtpMailer.SentFolder
                    && e.SourceMailbox?.Tenant?.Id == syncTenant?.Id)
                .ToList();

            var unstamped = inboxHistory.Where(e => string.IsNullOrEmpty(e.Folder)).ToList();
            if (unstamped.Count > 0)
            {
                foreach (var row in unstamped)
                    row.Folder = SmtpUtils.SmtpMailer.IncomingFolder;

                db.SaveChanges();
                App.Log.Info($"ImapSync: stamped {unstamped.Count} older history rows of "
                    + $"{owner.Name} as '{SmtpUtils.SmtpMailer.IncomingFolder}'.");
            }

            var knownMessageIds = new HashSet<string>(
                inboxHistory.Select(e => e.MessageId ?? "").Where(id => id.Length > 0), StringComparer.Ordinal);

            var ownRows = inboxHistory.Where(e => account.Mailbox == null
                    ? e.SourceMailbox == null
                    : e.SourceMailbox != null && e.SourceMailbox.Id == account.Mailbox.Id)
                .ToList();
            if (ownRows.Count == 0 && account.Mailbox != null && account.Mailbox.IsDefault)
                ownRows = inboxHistory.Where(e => e.SourceMailbox == null).ToList();
            var lastKnownMessage = ownRows.Count == 0 ? (DateTime?)null : ownRows.Max(e => e.Date);

            var lastRead = account.Mailbox?.LastSync;
            if (lastRead != null && (account.Mailbox.LastProblem == null || account.Mailbox.LastProblem < lastRead)
                && (lastKnownMessage == null || lastRead > lastKnownMessage))
                lastKnownMessage = lastRead;

            var ourDomains = MailboxUtils.OurDomains(db);
            var triageOn = InboundMailTriage.IsEnabled(db);

            var emails = MailInbox.List(db, account, ImapEmailService.SyncWindowDaysFor(lastKnownMessage));

            foreach (var email in emails)
            {
                foundEmails += 1;

                try
                {
                    var msgId = email.MessageId ?? "";
                    if (msgId.Length > 0 && knownMessageIds.Contains(msgId))
                        continue;

                    newEmails += 1;

                    var previousEmail = FindThread(db, email);

                    EmailUtils.IncomingSender sender = null;
                    InboundMailTriage.Verdict verdict = null;
                    ImapEmailService.IncomingMessage message = null;

                    if (!InboundMailTriage.IsOurThread(previousEmail))
                    {
                        sender = EmailUtils.ResolveIncomingSender(db, email);
                        if (sender?.Deal != null)
                        {
                            previousEmail = null;
                        }
                        else
                        {
                            var address = EmailUtils.ExtractAddress(email.From);
                            verdict = InboundMailTriage.RuleVerdict(address, email.Subject, ourDomains)
                                      ?? InboundMailTriage.DomainVerdict(db, address);

                            if (verdict == null && triageOn)
                            {
                                message = MailInbox.Fetch(db, account, email);
                                if (message == null)
                                {
                                    App.Log.Warning($"ImapSync: cannot fetch '{email.Subject}' from {email.From} "
                                        + $"(key {email.ImapUid}, {account.Source}) - the message is left for the next run.");
                                    continue;
                                }

                                verdict = InboundMailTriage.Classify(db, account, email, message.Body?.Body, sender, previousEmail);
                                if (verdict == null)
                                    continue;
                            }

                            if (verdict != null)
                            {
                                triaged += 1;
                                if (verdict.CreatesActivity)
                                {

                                    var goesOn = verdict.Deal == null && previousEmail?.Contact != null;
                                    if (!goesOn)
                                    {

                                        if (InboundMailTriage.IsPlaced(verdict))
                                        {
                                            message ??= MailInbox.Fetch(db, account, email);
                                            if (message == null)
                                            {
                                                App.Log.Warning($"ImapSync: cannot fetch message key {email.ImapUid} "
                                                    + $"from {account.Source} - left for the next run.");
                                                continue;
                                            }
                                        }

                                        sender = InboundMailTriage.Resolve(db, account, email, verdict, sender, message?.Body?.Body);
                                        previousEmail = null;
                                    }
                                }
                                else if (verdict.IsBounce)
                                {
                                    var bounce = MailInbox.Fetch(db, account, email);
                                    if (bounce != null)
                                        InboundMailTriage.BounceTask(db, email, bounce.Body?.Body);
                                }
                            }

                            if (verdict != null ? !verdict.CreatesActivity : sender == null && previousEmail == null)
                            {
                                RecordOnly(db, account, email, verdict, knownMessageIds);
                                continue;
                            }
                        }
                    }

                    message ??= MailInbox.Fetch(db, account, email);

                    if (message == null)
                    {
                        App.Log.Warning($"ImapSync: cannot fetch '{email.Subject}' from {email.From} "
                            + $"(key {email.ImapUid}, {account.Source}) - the message is left for the next run.");
                        continue;
                    }

                    var emailBody = message.Body;

                    var sentAt = email.Date.ToLocalTime();

                    Activity newEmailActivity;

                    if (previousEmail != null)
                    {
                        newEmailActivity = db.ActivitySet.Add(new Activity
                        {
                            Name = email.Subject,
                            AssignedTo = previousEmail.AssignedTo,
                            Type = ActivityType.IncomingEmail,
                            Contact = previousEmail.Contact,
                            Deal = previousEmail.Deal,
                            DefaultActivity = previousEmail.DefaultActivity,
                            PlannedTo = sentAt,
                            PlannedEnd = sentAt,
                            Source = ActivitySource.Email,

                            ActivityState = ActivityState.NEW,
                            EmailProvider = account.IsOutlook ? EmailProvider.Outlook : EmailProvider.Smtp,
                            EmailThreadId = previousEmail.EmailThreadId,
                            EmailMessageId = email.MessageId,

                            EmailSentAt = sentAt,
                            EmailQueued = true,

                            EmailFromEmail = email.From,
                            EmailToEmail = email.To,
                            EmailCcEmails = email.Cc,

                            EmailBodyHeader = emailBody.Header,
                            Description = emailBody.Body,
                            EmailSubject = email.Subject,

                            EmailReferences = email.References,
                            EmailInReplyTo = email.InReplyTo,
                        });
                        if (account.Mailbox != null)
                            newEmailActivity.Mailbox = account.Mailbox;

                        db.SaveChanges();

                        MeetingBookingUtils.NotifyInboundOnDormantDeal(db, newEmailActivity, newEmailActivity.Deal);
                    }
                    else
                    {

                        newEmailActivity = EmailUtils.TryCreateOrphanIncomingEmail(db, owner, email, emailBody, sender);
                        if (newEmailActivity != null)
                        {
                            if (account.Mailbox != null)
                                newEmailActivity.Mailbox = account.Mailbox;
                            if (account.IsOutlook)
                                newEmailActivity.EmailProvider = EmailProvider.Outlook;
                            db.SaveChanges();
                        }
                    }

                    if (newEmailActivity == null)
                        continue;

                    if (sender == null || !sender.InquiryCreated)
                        SmartActivityEngine.OnCustomerReplied(db, newEmailActivity);

                    var newEmailHistory = db.AppUserEmailHistorySet.Add(NewHistoryRow(account, email, verdict ?? KnownVerdict(previousEmail, sender)));
                    if (newEmailActivity.Deal != null)
                        newEmailHistory.ParsedDeal = newEmailActivity.Deal;
                    db.SaveChanges();
                    if (!string.IsNullOrEmpty(email.MessageId))
                        knownMessageIds.Add(email.MessageId);

                    var activityDeal = newEmailActivity.Deal;

                    if (activityDeal != null)
                    {
                        EmailUtils.SaveIncomingAttachments(db, newEmailActivity, activityDeal, message.Attachments, "ImapSync");
                    }
                    else if (message.Attachments.Count > 0)
                    {
                        App.Log.Info($"ImapSync: '{newEmailActivity.Name}' is not on a deal - "
                            + "the attachments will be materialized once the sales rep fills in the deal.");
                    }

                    newEmailHistory.ParsedActivity = newEmailActivity;
                    db.SaveChanges();

                    StageCriteria.ReadIncomingEmail(db, newEmailActivity);

                    parsedEmails += 1;

                    App.Log.Debug($"New incoming email: {email.Date} {email.From} {email.Subject} {email.To}");
                }
                catch (Exception emailEx)
                {
                    App.Log.Error($"ImapSync: message '{email.Subject}' from {email.From} (key {email.ImapUid}, "
                        + $"{account.Source}) could not be imported - skipped, the rest of the mailbox continues.", emailEx);
                    continue;
                }
            }

            if (account.Mailbox != null)
            {
                account.Mailbox.LastSync = DateTime.Now;
                account.Mailbox.LastError = "";
                db.SaveChanges();
            }

            if (newEmails >= 1)
                App.Log.Info($"{account.Source} found emails: {foundEmails}, new: {newEmails}, parsed: {parsedEmails}, triaged: {triaged}");
        }
        catch (Exception ex)
        {

            App.Log.Warning($"{account.Source} mail sync error: {ex} ");
            if (account.Mailbox != null)
            {
                account.Mailbox.LastProblem = DateTime.Now;
                account.Mailbox.LastError = ex.Message.Length > 500 ? ex.Message.Substring(0, 500) : ex.Message;
            }
        }
    }

    internal static Activity FindThread(AppDatabase db, ImapEmailService.EmailMetadata email)
    {
        Activity previousEmail = null;

        if (!string.IsNullOrWhiteSpace(email.InReplyTo))
        {
            previousEmail = TenantMatch.Activities(db)
                .Where(a => ((a.Type == ActivityType.OutgoingEmail && !string.IsNullOrWhiteSpace(a.EmailReferences))
                             || a.Type == ActivityType.IncomingEmail)
                            && a.EmailMessageId == email.InReplyTo)
                .OrderByDescending(a => a.EmailMessageId)
                .ThenByDescending(a => a.DateCreated)
                .FirstOrDefault();
        }

        if (previousEmail == null && !string.IsNullOrWhiteSpace(email.References))
        {
            var references = email.References.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            previousEmail = TenantMatch.Activities(db)
                .Where(a => (a.Type == ActivityType.OutgoingEmail || a.Type == ActivityType.IncomingEmail)
                            && !string.IsNullOrWhiteSpace(a.EmailMessageId) && references.Contains(a.EmailMessageId))
                .OrderByDescending(a => a.DateCreated)
                .FirstOrDefault();
        }

        return previousEmail;
    }

    private static InboundMailTriage.Verdict KnownVerdict(Activity previousEmail, EmailUtils.IncomingSender sender)
        => new InboundMailTriage.Verdict
        {
            Triage = MailTriage.KNOWN_CONTACT,
            Confidence = 1,
            Source = "known",
            Reason = previousEmail != null ? Texts.Format(App.Translations.Mail.TriageReplyInThread, previousEmail.Name) : Texts.Format(App.Translations.Mail.TriageKnownSender, sender?.Address),
        };

    private static void RecordOnly(AppDatabase db, MailAccount account, ImapEmailService.EmailMetadata email,
        InboundMailTriage.Verdict verdict, HashSet<string> knownMessageIds)
    {
        db.AppUserEmailHistorySet.Add(NewHistoryRow(account, email, verdict));
        db.SaveChanges();
        if (!string.IsNullOrEmpty(email.MessageId))
            knownMessageIds.Add(email.MessageId);
    }

    private static AppUserEmailHistory NewHistoryRow(MailAccount account, ImapEmailService.EmailMetadata meta,
        InboundMailTriage.Verdict verdict)
    {
        var row = new AppUserEmailHistory
        {
            Date = meta.Date.ToLocalTime(),
            MessageId = meta.MessageId ?? "",
            Subject = meta.Subject ?? "",
            From = meta.From ?? "",
            To = meta.To ?? "",
            Cc = meta.Cc ?? "",
            Mailbox = account.Email ?? "",
            User = account.Owner,
            Folder = SmtpUtils.SmtpMailer.IncomingFolder,
            ImapUid = meta.ImapUid ?? "",
            References = meta.References ?? "",
            UserAgent = meta.UserAgent ?? "",
            ContentType = meta.ContentType ?? "",
            InReplyTo = meta.InReplyTo ?? "",
            DkimSignature = meta.DkimSignature ?? "",
            Provider = account.IsOutlook ? EmailProvider.Outlook : EmailProvider.Smtp,
            MailTriage = verdict?.Triage ?? MailTriage.NONE,
            TriageConfidence = (decimal)Math.Round(verdict?.Confidence ?? 0, 3),
            TriageReason = verdict == null ? "" : $"[{verdict.Source}] {verdict.Reason}",
        };
        if (account.Mailbox != null)
            row.SourceMailbox = account.Mailbox;
        return row;
    }
}
