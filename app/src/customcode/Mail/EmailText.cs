namespace Closeveo;

using System;
using System.Text.RegularExpressions;

public static class EmailText
{

    internal static string Plain(string html)
    {
        if (string.IsNullOrEmpty(html))
            return "";
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    public static bool HasSignature(string body, string signature)
    {
        var exact = (signature ?? "").Trim();
        if (exact.Length == 0 || string.IsNullOrEmpty(body))
            return false;
        if (body.Contains(exact, StringComparison.Ordinal))
            return true;
        var words = Plain(exact);
        return words.Length > 0 && Plain(body).EndsWith(words, StringComparison.Ordinal);
    }

    public static string WithSignature(string body, string signature)
    {
        if (string.IsNullOrWhiteSpace(signature) || HasSignature(body, signature))
            return body ?? "";
        return (body ?? "") + signature;
    }

    public static string WithoutSignature(string body, string signature)
    {
        var exact = (signature ?? "").Trim();
        if (exact.Length == 0 || string.IsNullOrEmpty(body))
            return body ?? "";
        var at = body.LastIndexOf(exact, StringComparison.Ordinal);
        if (at < 0 || Plain(body.Substring(at + exact.Length)).Length > 0)
            return body;
        return body.Substring(0, at).TrimEnd();
    }

    internal const string SignatureContract =
@"SIGNATURE - re-attached in code.
The sender's signature block is appended after your text. End the body with the closing line of the e-mail and write
nothing after it: no sender name, role, company or contact details.";

    private static readonly string[] LinkTokens = { "offer_link", "document_link" };

    public static bool HasUnfilledDocumentLink(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        foreach (var token in LinkTokens)
            if (text.Contains("{{" + token + "}}", StringComparison.Ordinal) || text.Contains("[" + token + "]", StringComparison.Ordinal))
                return true;
        return false;
    }

    public static string ReviveDocumentLink(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        foreach (var token in LinkTokens)
            text = text.Replace("[" + token + "]", "{{" + token + "}}");
        return text;
    }

    public static string KeepDocumentLink(string text, Func<string, string> render)
    {
        if (string.IsNullOrEmpty(text) || render == null)
            return text;
        var shielded = text;
        foreach (var token in LinkTokens)
            shielded = shielded.Replace("{{" + token + "}}", Shield(token));
        var rendered = render(shielded) ?? "";
        foreach (var token in LinkTokens)
            rendered = rendered.Replace(Shield(token), "{{" + token + "}}");
        return rendered;
    }

    private static string Shield(string token) => "JVLINK_" + token + "_JVLINK";

    internal const string SubjectMarker = "@@@SUBJECT:";

    private const int MaxSubjectLength = 150;

    internal const string SubjectContract =
@"E-MAIL SUBJECT - one line before everything else, the only exception to the output format above.
Start the answer with exactly one line of the form
@@@SUBJECT: <the subject of this e-mail>
and continue on the next line with the output the format above asks for. The line is taken off in code and becomes
the subject of the e-mail; it is never part of the body.
Write the subject as plain text in the language of the body, at most 70 characters, specific to this customer and to
what this e-mail brings or asks for. Not a generic label, not the internal name of a step or a phase of our process,
no placeholder, no quotation marks, and no dash other than a plain hyphen.";

    private static readonly Regex SubjectLine = new Regex(
        @"^[ \t]*(?:<[^>\r\n]+>[ \t]*)*@@@SUBJECT:(?<subject>[^\r\n]*)\r?\n?",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string TakeSubject(string raw, out string subject)
    {
        subject = "";
        if (string.IsNullOrEmpty(raw) || raw.IndexOf(SubjectMarker, StringComparison.OrdinalIgnoreCase) < 0)
            return raw;

        var first = SubjectLine.Match(raw);
        if (!first.Success)
            return raw;
        subject = CleanSubject(first.Groups["subject"].Value);

        return SubjectLine.Replace(raw, "");
    }

    public static string CleanSubject(string value)
    {
        var text = Plain(value);
        text = Regex.Replace(text, @"\s*\u2014\s*", " - ");
        text = Regex.Replace(text, @"\s+\u2013\s+", " - ").Replace('\u2013', '-');
        text = text.Trim().Trim('"', '\'', '\u201E', '\u201C', '\u201D', '\u00AB', '\u00BB', '`').Trim();
        if (text.Length == 0 || text.Contains("{{") || text.Contains("[") || text.Contains("<"))
            return "";
        return text.Length > MaxSubjectLength ? text.Substring(0, MaxSubjectLength).Trim() : text;
    }

    public static bool SubjectIsNobodys(string current, string templateSubject, string templateSubjectRendered)
    {
        var now = (current ?? "").Trim();
        if (now.Length == 0)
            return true;
        return string.Equals(now, (templateSubject ?? "").Trim(), StringComparison.Ordinal)
            || string.Equals(now, (templateSubjectRendered ?? "").Trim(), StringComparison.Ordinal);
    }
}
