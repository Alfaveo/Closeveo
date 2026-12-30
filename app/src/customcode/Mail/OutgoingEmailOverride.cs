namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using MimeKit;

internal sealed class OutgoingEmailOverrideException : Exception
{
    public OutgoingEmailOverrideException(string message, Exception inner) : base(message, inner) { }
}

internal static class OutgoingEmailOverride
{

    public static string Address
    {
        get
        {
            if (!App.Features.OutgoingEmailOverride.IsEnabled)
                return "";

            var address = App.Features.OutgoingEmailOverride.Config.Email;
            if (string.IsNullOrWhiteSpace(address))
            {

                App.Log.Warning("Outgoing Email Override is enabled but its Email is empty - "
                    + "outgoing mail goes to its real recipients.");
                return "";
            }

            return address.Trim();
        }
    }

    public static bool IsActive => Address != "";

    public static List<string> Apply(IEnumerable<string> recipients, string field, string subject)
    {
        var original = (recipients ?? Enumerable.Empty<string>()).ToList();

        var address = Address;
        if (address == "")
            return original;

        App.Log.Warning($"Outgoing Email Override: {field} rewritten to {address} "
            + $"(originally {(original.Count == 0 ? "(none)" : string.Join(", ", original))}), subject='{subject}'");

        return new List<string> { address };
    }

    public static void Apply(MimeMessage message)
    {
        var address = Address;
        if (message == null || address == "")
            return;

        MailboxAddress mailbox;
        try
        {
            mailbox = MailboxAddress.Parse(address);
        }
        catch (Exception ex)
        {

            throw new OutgoingEmailOverrideException(
                $"Outgoing Email Override: '{address}' is not a valid e-mail address. "
                + "No message is sent while the override cannot be applied.", ex);
        }

        message.To.Clear();
        message.Cc.Clear();
        message.Bcc.Clear();
        message.To.Add(mailbox);
    }
}
