namespace Closeveo;

using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

public static class PublicLinks
{
    public static readonly TimeSpan Validity = TimeSpan.FromDays(60);

    public static string DocumentToken(AppDatabase db, GeneratedDocument document, DateTime? expiry = null)
    {
        if (document == null) return "";
        var until = (expiry ?? DateTime.Today.Add(Validity)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return until + "." + Sign(db, document, until);
    }

    public static string WhyNot(AppDatabase db, GeneratedDocument document, string token)
    {
        if (document == null) return "no document";
        if (string.IsNullOrWhiteSpace(token)) return "no token";
        var parts = token.Trim().Split('.');
        if (parts.Length != 2) return "malformed token";
        if (!DateTime.TryParseExact(parts[0], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry))
            return "malformed expiry";
        if (!InboundAuth.FixedEquals(Sign(db, document, parts[0]), parts[1]))
            return "the token belongs to another document";
        if (expiry.Date < DateTime.Today)
            return "the link has expired";
        return null;
    }

    public static bool CanOpen(AppDatabase db, GeneratedDocument document, string token) => WhyNot(db, document, token) == null;

    public static void Require(AppDatabase db, GeneratedDocument document, string token)
    {
        var why = WhyNot(db, document, token);
        if (why == null) return;
        App.Log.Warning($"[PublicLinks] document {document?.DocumentNumber}: refused ({why})");
        throw new BusinessException(App.Translations.Tenancy.LinkValidHasExpired);
    }

    public static string InvalidHtml() =>
        "<div style=\"padding:28px 16px;text-align:center;font-family:inherit\">"
        + "<div style=\"font-size:20px;font-weight:700;color:#b91c1c\">" + System.Net.WebUtility.HtmlEncode(App.Translations.Documents.PublicLinkInvalid) + "</div>"
        + "<div style=\"color:#6b7280;margin-top:6px\">" + System.Net.WebUtility.HtmlEncode(App.Translations.Documents.PublicLinkAskNew) + "</div></div>";

    private static string Sign(AppDatabase db, GeneratedDocument document, string expiry)
    {
        var tenant = document.Tenant;
        var key = Encoding.UTF8.GetBytes("closeveo:public-document:" + (tenant?.Id.ToString() ?? "-") + ":" + InstanceConfig.SecretsKey);
        using var hmac = new HMACSHA256(key);
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(document.Id.ToString("N") + "|" + expiry));
        return Convert.ToBase64String(mac, 0, 18).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
