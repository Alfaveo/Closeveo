namespace Closeveo;

using System.Text.Json;

public static class GatewaySearch
{
    public sealed class Hit
    {
        public string Title;
        public string Url;
        public string Snippet;
        public string Date;
    }

    public sealed class Result
    {
        public bool Ok;
        public List<Hit> Hits = new List<Hit>();
        public string Error;
        public decimal? Cost;
        public long Ms;
    }

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    internal static Func<string, string, (int status, string body)> SendOverride = null;

    public static Result Search(string tool, string query, string country = null, int maxResults = 8, IEnumerable<string> domains = null)
    {
        var result = new Result();
        if (string.IsNullOrWhiteSpace(tool))
        {
            result.Error = App.Translations.Research.SearchNoTool;
            return result;
        }

        var body = new Dictionary<string, object>
        {
            ["query"] = query,
            ["max_results"] = Math.Clamp(maxResults, 1, 20),
        };
        if (!string.IsNullOrWhiteSpace(country)) body["country"] = country.Trim().ToUpperInvariant();
        var domainList = (domains ?? Enumerable.Empty<string>()).Where(d => !string.IsNullOrWhiteSpace(d)).Take(20).ToList();
        if (domainList.Count > 0) body["search_domain_filter"] = domainList;
        var json = JsonSerializer.Serialize(body);
        var route = "/v1/search/" + Uri.EscapeDataString(tool.Trim());

        int status;
        string text;
        try
        {
            if (SendOverride != null)
                (status, text) = SendOverride(route, json);
            else
            {
                var r = AiGatewayClient.PostPassThrough(route, json, AiGatewayClient.Tags("Research", "search/" + tool, "search"), Timeout);
                status = (int)r.Status;
                text = r.Body;
                result.Cost = r.Cost;
                result.Ms = r.ElapsedMs;
            }
        }
        catch (Exception ex)
        {
            result.Error = Texts.Format(App.Translations.Research.SearchFailed, ex.Message);
            return result;
        }

        if (status < 200 || status >= 300)
        {
            result.Error = Texts.Format(App.Translations.Research.SearchHttp, status, Shorten(text, 300));
            return result;
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("results", out var hits) && hits.ValueKind == JsonValueKind.Array)
                foreach (var h in hits.EnumerateArray())
                    result.Hits.Add(new Hit
                    {
                        Title = Str(h, "title"),
                        Url = Str(h, "url"),
                        Snippet = Shorten(Str(h, "snippet"), 600),
                        Date = Str(h, "date"),
                    });
            result.Ok = true;
        }
        catch (JsonException ex)
        {
            result.Error = Texts.Format(App.Translations.Research.SearchNotJson, ex.Message);
        }
        return result;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Shorten(string s, int max) => s == null ? null : s.Length <= max ? s : s.Substring(0, max) + "...";
}
