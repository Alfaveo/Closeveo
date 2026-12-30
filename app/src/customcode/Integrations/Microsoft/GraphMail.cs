namespace Closeveo;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

public static class GraphMail
{
    public const string BaseUrl = "https://graph.microsoft.com/v1.0";

    private const int PageSize = 50;
    private const int MaxPages = 20;

    private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

    internal static Func<HttpMethod, string, string, (int Status, string Body)> TransportOverride = null;

    public sealed class GraphMailException : Exception
    {

        public int Status { get; }

        public GraphMailException(string message, int status, Exception inner = null) : base(message, inner)
        {
            Status = status;
        }

        public bool IsTransient => Status == 0 || Status == 401 || Status == 429 || Status >= 500;
    }

    internal static string MailboxRoot(MailAccount account)
    {
        var own = account?.Owner?.MicrosoftEmail?.Trim() ?? "";
        var email = account?.Email?.Trim() ?? "";
        if (email.Length == 0 || string.Equals(email, own, StringComparison.OrdinalIgnoreCase))
            return "/me";
        return "/users/" + Uri.EscapeDataString(email);
    }

    private static string Token(AppDatabase db, MailAccount account)
    {
        if (account?.Owner == null)
            throw new GraphMailException($"{account?.Source ?? "the mailbox"} has no owner whose Microsoft connection could be used", -1);
        var token = MicrosoftOAuthService.GetMailAccessToken(db, account.Owner, out var error);
        if (string.IsNullOrWhiteSpace(token))
            throw new GraphMailException($"{account.Source}: {error}", -1);
        return token;
    }

    private static (int Status, string Body) Call(AppDatabase db, MailAccount account, HttpMethod method, string url,
        string body = null, string contentType = "application/json", string prefer = null)
    {
        if (TransportOverride != null)
            return TransportOverride(method, url, body);

        if (Environment.GetEnvironmentVariable("JV_BLOCK_OUTBOUND_EMAIL") == "true"
            || Environment.GetEnvironmentVariable("JV_BLOCK_IMAP") == "true")
            throw new GraphMailException($"{account?.Source}: Microsoft mail is blocked in this local run (JV_BLOCK_IMAP / JV_BLOCK_OUTBOUND_EMAIL).", -1);

        var token = Token(db, account);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrWhiteSpace(prefer))
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        if (body != null)
            request.Content = new StringContent(body, Encoding.UTF8, contentType);

        try
        {
            using var response = Http.SendAsync(request).GetAwaiter().GetResult();
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var status = (int)response.StatusCode;
            if (status == 401 && account.Owner != null)
                MicrosoftOAuthService.InvalidateCache(account.Owner.Id);
            return (status, text);
        }
        catch (Exception ex)
        {
            throw new GraphMailException($"{account.Source}: Microsoft Graph did not answer ({ex.Message})", 0, ex);
        }
    }

    private static string ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body ?? "");
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var code = e.TryGetProperty("code", out var c) ? c.GetString() : "";
                var message = e.TryGetProperty("message", out var m) ? m.GetString() : "";
                return $"{code}: {message}";
            }
        }
        catch (JsonException) { }
        return (body ?? "").Length > 300 ? body.Substring(0, 300) : body ?? "";
    }

    public static void SendMime(AppDatabase db, MailAccount account, MimeKit.MimeMessage message)
    {

        OutgoingEmailOverride.Apply(message);

        string base64;
        using (var stream = new MemoryStream())
        {
            message.WriteTo(stream);
            base64 = Convert.ToBase64String(stream.ToArray());
        }

        var (status, body) = Call(db, account, HttpMethod.Post, $"{BaseUrl}{MailboxRoot(account)}/sendMail", base64, "text/plain");
        if (status != 202 && status != 200)
            throw new GraphMailException($"{account.Source}: Graph refused the message ({status} {ErrorOf(body)})", status);
    }

    public static List<ImapEmailService.EmailMetadata> ListInbox(AppDatabase db, MailAccount account, int days)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Max(1, days)).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var select = "id,internetMessageId,subject,from,toRecipients,ccRecipients,receivedDateTime,sentDateTime,internetMessageHeaders";
        var url = $"{BaseUrl}{MailboxRoot(account)}/mailFolders/inbox/messages"
            + $"?$filter=receivedDateTime ge {since}&$orderby=receivedDateTime desc&$top={PageSize}&$select={select}";

        var result = new List<ImapEmailService.EmailMetadata>();
        for (var page = 0; page < MaxPages && !string.IsNullOrWhiteSpace(url); page++)
        {
            var (status, body) = Call(db, account, HttpMethod.Get, url);
            if (status != 200)
                throw new GraphMailException($"{account.Source}: listing the inbox failed ({status} {ErrorOf(body)})", status);

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var items))
                foreach (var item in items.EnumerateArray())
                    result.Add(ParseMetadata(item));

            url = doc.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }
        return result;
    }

    internal static ImapEmailService.EmailMetadata ParseMetadata(JsonElement item)
    {
        string Str(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";

        string Address(JsonElement recipient)
        {
            if (!recipient.TryGetProperty("emailAddress", out var ea))
                return "";
            var name = ea.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var address = ea.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "";
            return name.Length > 0 && !string.Equals(name, address, StringComparison.OrdinalIgnoreCase)
                ? $"{name} <{address}>"
                : address;
        }

        string Recipients(string name) => item.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? string.Join(", ", list.EnumerateArray().Select(Address).Where(s => s.Length > 0))
            : "";

        string Header(string name)
        {
            if (!item.TryGetProperty("internetMessageHeaders", out var headers) || headers.ValueKind != JsonValueKind.Array)
                return "";
            foreach (var h in headers.EnumerateArray())
                if (string.Equals(h.TryGetProperty("name", out var n) ? n.GetString() : "", name, StringComparison.OrdinalIgnoreCase))
                    return h.TryGetProperty("value", out var v) ? (v.GetString() ?? "").Trim() : "";
            return "";
        }

        var sent = Str("sentDateTime");
        var received = Str("receivedDateTime");
        var stamp = sent.Length > 0 ? sent : received;
        var date = DateTime.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : DateTime.UtcNow;

        return new ImapEmailService.EmailMetadata
        {
            MessageId = Str("internetMessageId"),
            Subject = Str("subject"),
            From = item.TryGetProperty("from", out var from) ? Address(from) : "",
            To = Recipients("toRecipients"),
            Cc = Recipients("ccRecipients"),
            Bcc = "",

            References = string.Join(" ", Header("References").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)),
            InReplyTo = Header("In-Reply-To"),
            DkimSignature = "",
            ContentType = "",
            UserAgent = "",
            Date = date,

            ImapUid = Str("id"),
        };
    }

    public static ImapEmailService.IncomingMessage FetchMessage(AppDatabase db, MailAccount account, ImapEmailService.EmailMetadata meta)
    {
        try
        {
            var id = Uri.EscapeDataString(meta?.ImapUid ?? "");
            var (status, body) = Call(db, account, HttpMethod.Get,
                $"{BaseUrl}{MailboxRoot(account)}/messages/{id}?$select=body,hasAttachments",
                prefer: "outlook.body-content-type=\"html\"");
            if (status != 200)
            {
                App.Log.Warning($"GraphMail: cannot fetch '{meta?.Subject}' from {account.Source} ({status} {ErrorOf(body)}).");
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            var html = doc.RootElement.TryGetProperty("body", out var b) && b.TryGetProperty("content", out var c)
                ? c.GetString() ?? ""
                : "";
            var hasAttachments = doc.RootElement.TryGetProperty("hasAttachments", out var ha) && ha.ValueKind == JsonValueKind.True;

            return new ImapEmailService.IncomingMessage
            {
                Body = ImapEmailService.BuildIncomingBody(meta, html),
                Attachments = hasAttachments ? FetchAttachments(db, account, meta.ImapUid) : new List<ImapEmailService.IncomingAttachment>(),
            };
        }
        catch (Exception ex)
        {
            App.Log.Warning($"GraphMail: cannot fetch '{meta?.Subject}' from {account?.Source} ({ex.Message}).");
            return null;
        }
    }

    public static List<ImapEmailService.IncomingAttachment> FetchAttachments(AppDatabase db, MailAccount account, string messageId)
    {
        var result = new List<ImapEmailService.IncomingAttachment>();
        try
        {
            var (status, body) = Call(db, account, HttpMethod.Get,
                $"{BaseUrl}{MailboxRoot(account)}/messages/{Uri.EscapeDataString(messageId ?? "")}/attachments");
            if (status != 200)
            {
                App.Log.Warning($"GraphMail: attachments of message {messageId} in {account.Source} failed ({status} {ErrorOf(body)}).");
                return result;
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("value", out var items))
                return result;

            foreach (var a in items.EnumerateArray())
            {
                var type = a.TryGetProperty("@odata.type", out var t) ? t.GetString() : "";
                var inline = a.TryGetProperty("isInline", out var i) && i.ValueKind == JsonValueKind.True;
                if (type != "#microsoft.graph.fileAttachment" || inline)
                    continue;
                var bytes = a.TryGetProperty("contentBytes", out var cb) ? cb.GetString() : null;
                if (string.IsNullOrWhiteSpace(bytes))
                    continue;
                result.Add(new ImapEmailService.IncomingAttachment
                {
                    FileName = a.TryGetProperty("name", out var n) ? n.GetString() ?? "attachment" : "attachment",
                    Content = Convert.FromBase64String(bytes),
                });
            }
        }
        catch (Exception ex)
        {
            App.Log.Warning($"GraphMail: attachments of message {messageId} in {account?.Source} failed ({ex.Message}).");
        }
        return result;
    }
}
