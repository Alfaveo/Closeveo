namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class MailboxUtils
{

    public static List<Mailbox> MailboxesOf(AppDatabase db, AppUser user)
    {
        if (db == null || user == null)
            return new List<Mailbox>();
        return db.MailboxSet
            .Where(m => m.Owner == user && !m.Archived)
            .ToList()
            .OrderByDescending(m => m.IsDefault)
            .ThenBy(m => m.Name)
            .ToList();
    }

    public static bool UsesOutlook(AppDatabase db, AppUser user)
        => MailboxesOf(db, user).Any(m => m.EmailProvider == EmailProvider.Outlook);

    public static bool Serves(Mailbox mailbox, Product product)
    {
        if (mailbox == null || product == null)
            return false;
        var root = ProductFamilyUtils.Root(product);
        return (mailbox.Products ?? new List<Product>())
            .Any(p => p != null && (p.Id == product.Id || (root != null && ProductFamilyUtils.Root(p)?.Id == root.Id)));
    }

    public static Mailbox PickForProduct(IList<Mailbox> mailboxes, Product product, out string why)
    {
        why = null;
        if (mailboxes == null || mailboxes.Count == 0)
            return null;

        var byProduct = product == null ? new List<Mailbox>() : mailboxes.Where(m => Serves(m, product)).ToList();
        if (byProduct.Count > 0)
        {

            var chosen = byProduct.FirstOrDefault(m => m.IsDefault) ?? byProduct[0];
            why = byProduct.Count > 1
                ? $"product '{product.Name}' (also served by {string.Join(", ", byProduct.Where(m => m != chosen).Select(m => m.Name))})"
                : $"product '{product.Name}'";
            return chosen;
        }

        var fallback = mailboxes.FirstOrDefault(m => m.IsDefault);
        if (fallback != null)
        {
            why = "default mailbox";
            return fallback;
        }

        if (mailboxes.Count == 1)
        {
            why = "the only mailbox";
            return mailboxes[0];
        }

        why = null;
        return null;
    }

    public static MailAccount SenderFor(AppDatabase db, Activity activity, out string error)
    {
        error = null;
        var user = ActivityUtils.SafeAssignedTo(activity);

        var chosen = activity?.Mailbox;
        if (chosen != null && !chosen.Archived)
        {
            var account = MailAccount.FromMailbox(chosen);
            if (!account.CanSend)
            {
                error = account.IsOutlook
                    ? $"Mailbox '{chosen.Name}' is an Outlook mailbox and its owner '{chosen.Owner?.Name}' has not connected Microsoft ({MicrosoftOAuthService.WhyNotConnected(chosen.Owner)})."
                    : $"Mailbox '{chosen.Name}' has no complete SMTP settings (server, port, login, password).";
                return null;
            }
            return account;
        }

        if (user == null)
        {
            error = "The activity has no assigned user to send the e-mail from.";
            return null;
        }

        var mailboxes = MailboxesOf(db, user);
        if (mailboxes.Count > 0)
        {
            var product = ProductFamilyUtils.SelectedProduct(activity);
            var picked = PickForProduct(mailboxes, product, out var why);
            if (picked == null)
            {
                error = $"User '{user.Name}' has {mailboxes.Count} mailboxes, none of them serves "
                    + $"{(product == null ? "this activity (it has no product)" : $"product '{product.Name}'")} and none is the default - choose the mailbox on the activity.";
                return null;
            }

            var account = MailAccount.FromMailbox(picked);
            if (!account.CanSend)
            {
                error = account.IsOutlook
                    ? $"Mailbox '{picked.Name}' ({why}) is an Outlook mailbox and '{user.Name}' has not connected Microsoft ({MicrosoftOAuthService.WhyNotConnected(user)})."
                    : $"Mailbox '{picked.Name}' ({why}) has no complete SMTP settings (server, port, login, password).";
                return null;
            }
            return account;
        }

        error = $"User '{user.Name}' has no mailbox - add one in Mailboxes.";
        return null;
    }

    public static Mailbox ReplyMailbox(AppDatabase db, AppUser user, Activity original)
    {
        if (user == null)
            return null;
        var arrivedIn = original?.Mailbox;
        if (arrivedIn != null && !arrivedIn.Archived && arrivedIn.Owner != null && arrivedIn.Owner.Id == user.Id)
            return arrivedIn;
        var mailboxes = MailboxesOf(db, user);
        return mailboxes.Count == 0 ? null : PickForProduct(mailboxes, ProductFamilyUtils.SelectedProduct(original), out _);
    }

    public static List<MailAccount> ReadingAccounts(AppDatabase db, DateTime backoffBefore)
    {
        var result = new List<MailAccount>();
        foreach (var m in db.MailboxSet.Where(m => !m.Archived).ToList().Where(m => m.ReadInbound && m.Owner != null))
        {
            if (m.LastProblem != null && m.LastProblem > backoffBefore)
                continue;
            var account = MailAccount.FromMailbox(m);
            if (account.CanRead)
                result.Add(account);
        }
        return result;
    }

    public static HashSet<string> OurDomains(AppDatabase db)
    {

        var addresses = TenantMatch.Users(db)
            .Select(u => new { u.Email, u.MicrosoftEmail })
            .ToArray()
            .SelectMany(u => new[] { u.Email, u.MicrosoftEmail })
            .Concat(TenantMatch.Mailboxes(db).Select(m => m.Email).ToArray())
            .Concat(TenantMatch.Mailboxes(db).Select(m => m.SmtpLogin).ToArray());

        return new HashSet<string>(
            addresses
                .Select(a => InquiryUtils.CompanyWebFromEmail(a))
                .Where(d => !string.IsNullOrWhiteSpace(d)),
            StringComparer.OrdinalIgnoreCase);
    }

}
