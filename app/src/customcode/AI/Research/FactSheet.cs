namespace Closeveo;

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed class FactSheet
{
    public const string RegisterSource = "register";

    public static readonly string[] Fields =
    {
        "name", "registration_number", "vat", "country", "web", "industry", "employees", "founded",
        "street", "city", "zip", "linkedin", "products", "customers", "locations", "languages", "logo_url", "brand_colors",
    };

    private static readonly HashSet<string> RegisterOnly = new HashSet<string> { "registration_number", "vat" };

    public const string Contract = @"OUTPUT FORMAT - STRICT. Answer with ONE JSON object and nothing else (no Markdown fence):
{""facts"":[{""field"":""<field>"",""value"":""<text>"",""source"":""<source>""}],""summary"":""<text>"",""summary_sources"":[""<source>""]}
<field> is one of: " + "name, registration_number, vat, country, web, industry, employees, founded, street, city, zip, linkedin, products, customers, locations, languages, logo_url, brand_colors" + @".
<source> is an address a tool result named as its source in this conversation, or ""register"" for a business register answer.
registration_number and vat only with the source ""register"". country is an ISO 3166-1 alpha-2 code. employees is a number. brand_colors are hex colours separated by commas.
A fact without such a source is left out. One fact per field, except products, customers and locations, which are one comma-separated value.";

    public sealed class Fact
    {
        public string Field;
        public string Value;
        public string Source;
    }

    public List<Fact> Facts = new List<Fact>();
    public string Summary;
    public List<string> SummarySources = new List<string>();

    public List<string> Dropped = new List<string>();

    public string Value(string field) => Facts.FirstOrDefault(f => f.Field == field)?.Value;

    public static FactSheet FromStored(string factsJson)
    {
        var sheet = new FactSheet();
        if (string.IsNullOrWhiteSpace(factsJson))
            return sheet;
        try
        {
            using var doc = JsonDocument.Parse(factsJson);
            if (doc.RootElement.TryGetProperty("facts", out var facts) && facts.ValueKind == JsonValueKind.Array)
                foreach (var f in facts.EnumerateArray())
                {
                    var field = Str(f, "Field") ?? Str(f, "field");
                    var value = Str(f, "Value") ?? Str(f, "value");
                    if (!string.IsNullOrEmpty(field) && !string.IsNullOrEmpty(value) && Fields.Contains(field))
                        sheet.Facts.Add(new Fact { Field = field, Value = value, Source = Str(f, "Source") ?? Str(f, "source") });
                }
            sheet.Summary = Str(doc.RootElement, "summary");
        }
        catch (JsonException) { }
        return sheet;
    }

    public static FactSheet Parse(string answer, IEnumerable<string> knownSources)
    {
        var sheet = new FactSheet();
        var known = (knownSources ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var json = ExtractJson(answer);
        if (json == null)
        {
            sheet.Dropped.Add(App.Translations.Research.DropNotObject);
            return sheet;
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            sheet.Dropped.Add(Texts.Format(App.Translations.Research.DropNotJson, ex.Message));
            return sheet;
        }

        if (root.TryGetProperty("facts", out var facts) && facts.ValueKind == JsonValueKind.Array)
            foreach (var f in facts.EnumerateArray())
            {
                var field = Str(f, "field")?.Trim().ToLowerInvariant();
                var value = Str(f, "value")?.Trim();
                var source = Str(f, "source")?.Trim();
                if (string.IsNullOrEmpty(field) || string.IsNullOrEmpty(value))
                    continue;
                if (!Fields.Contains(field)) { sheet.Dropped.Add(Texts.Format(App.Translations.Research.DropNotAllowed, field)); continue; }
                if (sheet.Facts.Any(x => x.Field == field)) { sheet.Dropped.Add(Texts.Format(App.Translations.Research.DropSecondValue, field)); continue; }
                var cited = MatchSource(source, known);
                if (cited == null) { sheet.Dropped.Add(Texts.Format(App.Translations.Research.DropSourceNotRead, field, Shorten(source, 80))); continue; }
                if (RegisterOnly.Contains(field) && cited != RegisterSource) { sheet.Dropped.Add(Texts.Format(App.Translations.Research.DropRegisterOnly, field)); continue; }
                var normalized = Normalize(field, value, out var why);
                if (normalized == null) { sheet.Dropped.Add($"{field}: {why}"); continue; }
                sheet.Facts.Add(new Fact { Field = field, Value = normalized, Source = cited });
            }

        var summary = Str(root, "summary")?.Trim();
        var summarySources = new List<string>();
        if (root.TryGetProperty("summary_sources", out var ss) && ss.ValueKind == JsonValueKind.Array)
            foreach (var s in ss.EnumerateArray())
            {
                var cited = s.ValueKind == JsonValueKind.String ? MatchSource(s.GetString(), known) : null;
                if (cited != null && !summarySources.Contains(cited)) summarySources.Add(cited);
            }

        if (!string.IsNullOrEmpty(summary) && summarySources.Count > 0)
        {
            sheet.Summary = Shorten(summary, 1500);
            sheet.SummarySources = summarySources;
        }
        else if (!string.IsNullOrEmpty(summary))
            sheet.Dropped.Add(App.Translations.Research.DropSummaryNoSource);
        return sheet;
    }

    internal static string MatchSource(string source, List<string> known)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;
        var s = source.Trim();
        if (s.Equals(RegisterSource, StringComparison.OrdinalIgnoreCase))
            return known.Contains(RegisterSource) ? RegisterSource : null;
        var exact = known.FirstOrDefault(k => Same(k, s));
        if (exact != null)
            return exact;
        var host = HostOf(s);
        return host == null ? null : known.FirstOrDefault(k => k != RegisterSource && HostOf(k) == host);
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string HostOf(string url)
    {
        if (!Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var u))
            return null;
        var h = u.Host.ToLowerInvariant();
        return h.StartsWith("www.") ? h.Substring(4) : h;
    }

    private static readonly Regex Hex = new Regex(@"#[0-9a-fA-F]{6}\b|#[0-9a-fA-F]{3}\b", RegexOptions.Compiled);

    internal static string Normalize(string field, string value, out string why)
    {
        why = null;
        var v = value.Length > 500 ? value.Substring(0, 500) : value;
        switch (field)
        {
            case "country":
                var c = v.Trim().ToUpperInvariant();
                if (c == "UK") c = "GB";
                if (!Regex.IsMatch(c, "^[A-Z]{2}$")) { why = App.Translations.Research.WhyNotIso; return null; }
                return c;
            case "web":
            case "logo_url":
                var url = v.Contains("://") ? v : "https://" + v;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
                { why = App.Translations.Research.WhyNotWeb; return null; }
                return field == "web" ? u.GetLeftPart(UriPartial.Authority) + "/" : u.ToString();
            case "linkedin":
                if (!Regex.IsMatch(v, @"^https?://([a-z]{2,3}\.)?linkedin\.com/company/[^/\s?#]+", RegexOptions.IgnoreCase))
                { why = App.Translations.Research.WhyOnlyLinkedin; return null; }
                return Regex.Match(v, @"^https?://([a-z]{2,3}\.)?linkedin\.com/company/[^/\s?#]+", RegexOptions.IgnoreCase).Value;
            case "employees":
                var digits = Regex.Match(v.Replace(" ", "").Replace(" ", ""), @"\d+");
                if (!digits.Success || !int.TryParse(digits.Value, out var n) || n <= 0 || n > 10_000_000) { why = App.Translations.Research.WhyNotNumber; return null; }
                return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case "brand_colors":
                var colors = Hex.Matches(v).Select(m => m.Value.ToLowerInvariant()).Distinct().Take(6).ToList();
                if (colors.Count == 0) { why = App.Translations.Research.WhyNoHex; return null; }
                return string.Join(", ", colors);
            default:
                return Regex.Replace(v, @"\s+", " ").Trim();
        }
    }

    internal static string ExtractJson(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        return start >= 0 && end > start ? answer.Substring(start, end - start + 1) : null;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null
            : null;

    private static string Shorten(string s, int max) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + "…";

    private static string LabelOf(string field) => field switch
    {
        "name" => App.Translations.Research.LabelName,
        "registration_number" => App.Translations.Research.LabelRegistrationNumber,
        "vat" => App.Translations.Research.LabelVat,
        "country" => App.Translations.Research.LabelCountry,
        "web" => App.Translations.Research.LabelWeb,
        "industry" => App.Translations.Research.LabelIndustry,
        "employees" => App.Translations.Research.LabelEmployees,
        "founded" => App.Translations.Research.LabelFounded,
        "street" => App.Translations.Research.LabelStreet,
        "city" => App.Translations.Research.LabelCity,
        "zip" => App.Translations.Research.LabelZip,
        "linkedin" => App.Translations.Research.LabelLinkedin,
        "products" => App.Translations.Research.LabelProducts,
        "customers" => App.Translations.Research.LabelCustomers,
        "locations" => App.Translations.Research.LabelLocations,
        "languages" => App.Translations.Research.LabelLanguages,
        "logo_url" => App.Translations.Research.LabelLogoUrl,
        "brand_colors" => App.Translations.Research.LabelBrandColors,
        _ => field,
    };

    public string ToHtml(string headline)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"research-sheet\" style=\"font-size:14px;line-height:1.45\">");
        if (!string.IsNullOrEmpty(headline))
            sb.Append("<p style=\"color:#666;margin:0 0 8px\">").Append(Enc(headline)).Append("</p>");
        if (!string.IsNullOrEmpty(Summary))
        {
            sb.Append("<p style=\"margin:0 0 10px\">").Append(Enc(Summary)).Append(" ");
            foreach (var s in SummarySources) sb.Append(SourceLink(s)).Append(' ');
            sb.Append("</p>");
        }
        if (Facts.Count > 0)
        {
            sb.Append("<table style=\"border-collapse:collapse;width:100%\">");
            foreach (var f in Facts.OrderBy(f => Array.IndexOf(Fields, f.Field)))
            {
                sb.Append("<tr><td style=\"padding:3px 8px 3px 0;color:#666;white-space:nowrap;vertical-align:top\">")
                  .Append(Enc(LabelOf(f.Field))).Append("</td><td style=\"padding:3px 8px 3px 0\">");
                if (f.Field == "brand_colors")
                    foreach (var c in f.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                        sb.Append("<span style=\"display:inline-block;width:14px;height:14px;border:1px solid #ccc;vertical-align:middle;background:")
                          .Append(Enc(c)).Append("\"></span> ").Append(Enc(c)).Append(' ');
                else if (f.Field is "web" or "linkedin" or "logo_url")
                    sb.Append(Link(f.Value, f.Value));
                else
                    sb.Append(Enc(f.Value));
                sb.Append("</td><td style=\"padding:3px 0;font-size:12px\">").Append(SourceLink(f.Source)).Append("</td></tr>");
            }
            sb.Append("</table>");
        }
        else
            sb.Append("<p>").Append(Enc(App.Translations.Research.NoFactFound)).Append("</p>");
        if (Dropped.Count > 0)
            sb.Append("<p style=\"color:#888;font-size:12px;margin-top:8px\">").Append(Enc(App.Translations.Research.LeftOut)).Append(" ").Append(Enc(string.Join("; ", Dropped.Take(12)))).Append("</p>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string SourceLink(string source) =>
        source == RegisterSource ? "<em>register</em>" : Link(source, HostOf(source) ?? "source");

    private static string Link(string url, string text) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
            ? $"<a href=\"{Enc(u.ToString())}\" target=\"_blank\" rel=\"noopener noreferrer\">{Enc(text)}</a>"
            : Enc(text);

    internal static string Enc(string s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");
}
