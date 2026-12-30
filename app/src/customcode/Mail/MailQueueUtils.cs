namespace Closeveo;

using System;

public static class MailQueueUtils
{

    public const string KindActivity = "ACTIVITY";

    public const string KindNotification = "NOTIFICATION";

    public const int MaxAttempts = 2;

    public const int BatchSize = 50;

    public static readonly TimeSpan SendingWatchdog = TimeSpan.FromMinutes(15);

    private const int BodyPreviewChars = 4000;

    public static MailQueue EnqueueActivity(AppDatabase db, Activity activity, string recipient,
        string subject, string body, AppUser mailboxOwner)
    {
        if (db == null || activity == null)
            return null;

        var row = db.MailQueueSet.Add(new MailQueue
        {
            MailQueueState = MailQueueState.QUEUED,
            Kind = KindActivity,
            Name = RowName(subject, recipient),

            ScheduledFor = DateTime.Now,
            Attempts = 0,
            Recipient = recipient ?? "",
            Subject = subject ?? "",
            BodyHtml = Preview(body),
            IsHtml = true,
            InReplyTo = activity.EmailInReplyTo ?? "",
            References = activity.EmailReferences ?? "",
            LastError = "",
            MessageId = "",
        });

        row.Activity = activity;

        db.SaveChanges();

        App.Log.Info($"MailQueue: queued '{activity.Name}' to {recipient} "
            + $"(from {(mailboxOwner?.Name ?? "-")}) — it goes out at the next run.");
        return row;
    }

    public static MailQueue EnqueueNotification(AppDatabase db, string recipient, string subject,
        string htmlBody, bool isHtml = true)
    {
        if (db == null)
            return null;

        if (string.IsNullOrWhiteSpace(recipient))
        {
            App.Log.Warning($"MailQueue: notification '{subject}' has no recipient, nothing queued.");
            return null;
        }

        if (!TenantConfig.AmbientSmtp().Enabled)
        {
            App.Log.Warning($"MailQueue: notification '{subject}' to {recipient} NOT queued — "
                + "no application mailer (the tenant's SMTP or the Emails feature) is on.");
            return null;
        }

        var row = db.MailQueueSet.Add(new MailQueue
        {

            Tenant = TenantMatch.TenantOf(db),
            MailQueueState = MailQueueState.QUEUED,
            Kind = KindNotification,
            Name = RowName(subject, recipient),
            ScheduledFor = DateTime.Now,
            Attempts = 0,
            Recipient = recipient,
            Subject = subject ?? "",

            BodyHtml = htmlBody ?? "",
            IsHtml = isHtml,
            InReplyTo = "",
            References = "",
            LastError = "",
            MessageId = "",
        });

        db.SaveChanges();
        App.Log.Debug($"MailQueue: queued notification '{subject}' to {recipient}.");
        return row;
    }

    public static int Flush(AppDatabase db)
    {
        if (db == null)
            return 0;

        SweepStuckSending(db);

        var now = DateTime.Now;

        var due = db.MailQueueSet
            .Where(m => m.MailQueueState == MailQueueState.QUEUED && m.ScheduledFor <= now)
            .OrderBy(m => m.ScheduledFor)
            .ToList()
            .Take(BatchSize)
            .Select(m => m.Id)
            .ToList();

        if (due.Count == 0)
            return 0;

        var sent = 0;
        var failed = 0;
        var requeued = 0;

        foreach (var id in due)
        {
            var row = Claim(db, id);
            if (row == null)
                continue;

            Outcome outcome;
            using (TenantRun.Enter(row.Tenant ?? row.Activity?.Deal?.Tenant ?? row.Activity?.Tenant))
                outcome = Deliver(db, row);
            switch (outcome)
            {
                case Outcome.Sent: sent++; break;
                case Outcome.Requeued: requeued++; break;
                default: failed++; break;
            }
        }

        App.Log.Info($"FlushMailQueue: {due.Count} due — {sent} sent, {requeued} to retry, {failed} failed.");
        return sent;
    }

    private enum Outcome { Sent, Requeued, Failed }

    private static MailQueue Claim(AppDatabase db, Guid id)
    {
        var row = db.MailQueueSet.FirstOrDefault(m => m.Id == id);
        if (row == null)
            return null;

        var claimed = false;

        ConcurrentSave.Run(db,
            reload: () => { row = db.MailQueueSet.FirstOrDefault(m => m.Id == id); },
            apply: () =>
            {
                claimed = false;

                if (row == null)
                    return false;

                if (row.MailQueueState != MailQueueState.QUEUED)
                    return false;

                if (!MoveTo(row, MailQueueState.SENDING, "claim"))
                    return false;

                row.ScheduledFor = DateTime.Now;
                claimed = true;
                return true;
            },
            what: $"MailQueue claim {id}");

        return claimed ? row : null;
    }

    private static Outcome Deliver(AppDatabase db, MailQueue row)
    {
        string error;
        bool isTransient;
        var ok = row.Kind == KindNotification
            ? DeliverNotification(db, row, out error, out isTransient)
            : DeliverActivity(db, row, out error, out isTransient);

        row.Attempts = row.Attempts + 1;

        if (ok)
        {
            row.SentAt = DateTime.Now;
            row.LastError = "";
            MoveTo(row, MailQueueState.SENT, "sent");
            db.SaveChanges();
            return Outcome.Sent;
        }

        if (isTransient && row.Attempts < MaxAttempts)
        {
            row.LastError = error ?? "";

            row.ScheduledFor = DateTime.Now;
            MoveTo(row, MailQueueState.QUEUED, "retry");
            db.SaveChanges();
            App.Log.Warning($"MailQueue: '{row.Subject}' to {row.Recipient} failed ({error}) — "
                + $"attempt {row.Attempts} of {MaxAttempts}, retrying at the next run.");
            return Outcome.Requeued;
        }

        row.LastError = error ?? "";
        MoveTo(row, MailQueueState.FAILED, "failed");
        db.SaveChanges();

        ReleaseActivityClaim(db, row, $"The e-mail was not sent: {error}");

        App.Log.Error($"MailQueue: '{row.Subject}' to {row.Recipient} FAILED after {row.Attempts} "
            + $"attempt(s) — {error}");
        return Outcome.Failed;
    }

    private static bool DeliverActivity(AppDatabase db, MailQueue row, out string error, out bool isTransient)
    {
        error = null;
        isTransient = false;

        var activity = row?.Activity;
        if (activity == null)
        {
            error = "The activity this e-mail belongs to no longer exists.";
            return false;
        }

        return EmailUtils.DeliverQueuedActivityEmail(db, activity, row, out error, out isTransient);
    }

    private static bool DeliverNotification(AppDatabase db, MailQueue row, out string error, out bool isTransient)
    {
        error = null;
        isTransient = false;

        try
        {
            var builder = SmtpUtils.SmtpMailer.Default.NewAppEmail()
                .AddRecipient(row.Recipient)
                .SetSubject(row.Subject ?? "");

            if (row.IsHtml)
                builder = builder.SetHtmlContent(row.BodyHtml ?? "");
            else
                builder = builder.SetPlainContent(row.BodyHtml ?? "");

            if (!string.IsNullOrWhiteSpace(row.InReplyTo))
                builder = builder.SetInReplyTo(row.InReplyTo);

            if (!string.IsNullOrWhiteSpace(row.References))
                builder = builder.SetReferences(row.References);

            var messageId = builder.Send();

            if (messageId == null)
            {
                error = "Nothing was sent: the Emails feature is disabled.";
                return false;
            }

            row.MessageId = messageId;
            return true;
        }
        catch (SmtpUtils.MailSendException ex)
        {
            error = ex.Message;
            isTransient = ex.IsTransient;
            return false;
        }
        catch (Exception ex)
        {

            error = ex.Message;
            isTransient = true;
            return false;
        }
    }

    private static void SweepStuckSending(AppDatabase db)
    {
        var cutoff = DateTime.Now - SendingWatchdog;

        var stuck = db.MailQueueSet
            .Where(m => m.MailQueueState == MailQueueState.SENDING && m.ScheduledFor < cutoff)
            .ToList();

        foreach (var row in stuck)
        {
            row.LastError = Texts.In(row.Tenant, () => App.Translations.Mail.UnknownOutcome);
            MoveTo(row, MailQueueState.FAILED, "watchdog");
            db.SaveChanges();

            App.Log.Error($"MailQueue: '{row.Subject}' to {row.Recipient} was SENDING since "
                + $"{row.ScheduledFor:g} and its process is gone — marked FAILED with an unknown "
                + "outcome. It was NOT re-queued; check the sent mail before resending.");
        }
    }

    public static CommandResult Cancel(AppDatabase db, MailQueue row)
    {
        if (db == null || row == null)
            return new CommandResult(false, App.Translations.Mail.ThereMessageCancel);

        if (row.MailQueueState == MailQueueState.SENT)
            return new CommandResult(false, App.Translations.Mail.MessageHasAlreadyBeenSent);

        if (row.MailQueueState == MailQueueState.SENDING)
            return new CommandResult(false, App.Translations.Mail.MessageBeingSentRightNow);

        if (row.MailQueueState == MailQueueState.CANCELLED)
            return new CommandResult(true, App.Translations.Mail.MessageAlreadyCancelled);

        if (!MoveTo(row, MailQueueState.CANCELLED, "cancel"))
            return new CommandResult(false, Texts.Format(App.Translations.Mail.MessageCannotMoveCancelledAdd, row.MailQueueState?.Code));

        row.LastError = "";
        db.SaveChanges();

        ReleaseActivityClaim(db, row, "The e-mail was cancelled before it was sent.");

        App.Log.Info($"MailQueue: '{row.Subject}' to {row.Recipient} was cancelled before sending.");
        return new CommandResult(true, App.Translations.Mail.MessageCancelledWillSent);
    }

    public static CommandResult SendNow(AppDatabase db, MailQueue row)
    {
        if (db == null || row == null)
            return new CommandResult(false, App.Translations.Mail.ThereMessageSend);

        if (row.MailQueueState == MailQueueState.SENT)
            return new CommandResult(false, App.Translations.Mail.MessageHasAlreadyBeenSent2);

        if (row.MailQueueState == MailQueueState.SENDING)
            return new CommandResult(false, App.Translations.Mail.MessageBeingSentRightNow2);

        if (row.MailQueueState == MailQueueState.FAILED)
            return new CommandResult(false, App.Translations.Mail.MessageFailedTryAgain);

        if (row.MailQueueState == MailQueueState.CANCELLED)
            return new CommandResult(false, App.Translations.Mail.MessageCancelledSendEMail);

        var claimed = Claim(db, row.Id);
        if (claimed == null)
            return new CommandResult(false, App.Translations.Mail.MessageAlreadyBeingHandledQueue);

        var outcome = Deliver(db, claimed);

        if (outcome == Outcome.Sent)
            return new CommandResult(true, Texts.Format(App.Translations.Mail.Sent, claimed.Recipient));

        if (outcome == Outcome.Requeued)
            return new CommandResult(false, Texts.Format(App.Translations.Mail.SendingFailedMessageBackQueue, claimed.LastError));

        return new CommandResult(false, Texts.Format(App.Translations.Mail.SendingFailed, claimed.LastError));
    }

    public static CommandResult Retry(AppDatabase db, MailQueue row)
    {
        if (db == null || row == null)
            return new CommandResult(false, App.Translations.Mail.ThereMessageRetry);

        if (row.MailQueueState == MailQueueState.SENT)
            return new CommandResult(false, App.Translations.Mail.MessageHasAlreadyBeenSent2);

        if (row.MailQueueState == MailQueueState.SENDING)
            return new CommandResult(false, App.Translations.Mail.MessageBeingSentRightNow2);

        if (row.MailQueueState == MailQueueState.QUEUED)
            return new CommandResult(true, App.Translations.Mail.MessageAlreadyQueue);

        if (!MoveTo(row, MailQueueState.QUEUED, "retry"))
            return new CommandResult(false, Texts.Format(App.Translations.Mail.MessageCannotMoveQueuedAdd, row.MailQueueState?.Code));

        row.Attempts = 0;
        row.LastError = "";
        row.ScheduledFor = DateTime.Now;
        db.SaveChanges();

        ClaimActivity(db, row);

        App.Log.Info($"MailQueue: '{row.Subject}' to {row.Recipient} was put back in the queue by hand.");
        return new CommandResult(true, App.Translations.Mail.MessageBackQueueGoesOut);
    }

    private static bool MoveTo(MailQueue row, MailQueueState target, string what)
    {
        if (row == null || target == null)
            return false;

        if (row.MailQueueState == target)
            return true;

        App.Log.Debug($"MailQueue: '{row.Name}' {row.MailQueueState?.Code} → {target.Code} ({what}).");
        row.MailQueueState = target;
        return true;
    }

    private static void ReleaseActivityClaim(AppDatabase db, MailQueue row, string reason)
    {
        if (row.Kind != KindActivity)
            return;

        try
        {
            var activity = row?.Activity;
            if (activity == null)
                return;

            activity.EmailQueued = false;
            activity.ErrorMessage = reason ?? "";
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"MailQueue: could not release the send claim of '{row.Subject}' ({ex.Message}). "
                + "The activity will look sent — clear EmailQueued by hand to send it again.");
        }
    }

    private static void ClaimActivity(AppDatabase db, MailQueue row)
    {
        if (row.Kind != KindActivity)
            return;

        try
        {
            var activity = row?.Activity;
            if (activity == null)
                return;

            activity.EmailQueued = true;
            activity.ErrorMessage = "";
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"MailQueue: could not re-take the send claim of '{row.Subject}' ({ex.Message}).");
        }
    }

    private static string RowName(string subject, string recipient)
    {
        if (!string.IsNullOrWhiteSpace(subject))
            return subject;

        return string.IsNullOrWhiteSpace(recipient) ? "(e-mail)" : recipient;
    }

    private static string Preview(string body)
    {
        if (string.IsNullOrEmpty(body))
            return "";

        return body.Length <= BodyPreviewChars
            ? body
            : body.Substring(0, BodyPreviewChars) + "\n<!-- … preview truncated; the message is composed from the activity at send time -->";
    }
}
