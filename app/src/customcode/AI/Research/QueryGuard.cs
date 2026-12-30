namespace Closeveo;

using System.Text.RegularExpressions;

public static class QueryGuard
{
    private static readonly Regex Email = new Regex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);

    private static readonly Regex Phone = new Regex(@"\+?\d[\d \-./()]{6,}\d", RegexOptions.Compiled);
    private static readonly Regex PlainId = new Regex(@"^\d{6,10}$", RegexOptions.Compiled);

    public const int MaxLength = 200;

    public static string Check(string query, IEnumerable<string> personNames)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0)
            return "the query is empty";
        if (q.Length > MaxLength)
            return $"the query is longer than {MaxLength} characters";
        if (Email.IsMatch(q))
            return "a query must not contain an e-mail address - search for the company, not a person";
        foreach (Match m in Phone.Matches(q))
        {
            var digitsOnly = m.Value.Trim();
            if (!PlainId.IsMatch(digitsOnly))
                return "a query must not contain a phone number - search for the company, not a person";
        }
        foreach (var name in personNames ?? Enumerable.Empty<string>())
        {
            var n = (name ?? "").Trim();

            if (n.Length < 5 || !n.Contains(' '))
                continue;
            if (SiteDiscovery.Fold(q).Contains(SiteDiscovery.Fold(n)))
                return "a query must not name a contact person - search for the company";
        }
        return null;
    }
}
