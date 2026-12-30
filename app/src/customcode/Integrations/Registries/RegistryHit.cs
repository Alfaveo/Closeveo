namespace Closeveo;

using System.Net.Http;
using System.Text.Json;

public sealed class RegistryHit
{
    public string Source { get; set; }

    public string Country { get; set; }

    public string RegistryId { get; set; }
    public string ICO { get; set; }
    public string Name { get; set; }
    public string Adress { get; set; }
    public string Street { get; set; }
    public string City { get; set; }
    public string ZIP { get; set; }
    public string HomeNumber { get; set; }
    public string ReferenceNumber { get; set; }
    public string MunicipalDistrict { get; set; }
    public string CourtMark { get; set; }
    public string VAT { get; set; }
    public string Web { get; set; }
    public bool Active { get; set; } = true;

    public override string ToString() =>
        $"{Name} ({(string.IsNullOrEmpty(ICO) ? RegistryId : ICO)}, {Source})";
}

public sealed class RegistryEndpoint
{
    public string BaseUrl { get; set; }
    public string ApiKey { get; set; }

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public string Url(string defaultBase, string pathAndQuery)
    {
        var b = string.IsNullOrWhiteSpace(BaseUrl) ? defaultBase : BaseUrl.Trim();
        return b.TrimEnd('/') + "/" + pathAndQuery.TrimStart('/');
    }
}

public sealed class RegistryAnswer
{
    public List<RegistryHit> Hits { get; set; } = new List<RegistryHit>();
    public string Problem { get; set; }

    public static RegistryAnswer Of(IEnumerable<RegistryHit> hits) =>
        new RegistryAnswer { Hits = (hits ?? Enumerable.Empty<RegistryHit>()).Where(h => h != null).ToList() };

    public static RegistryAnswer Failed(string problem) => new RegistryAnswer { Problem = problem };
}

public static class RegistryHttp
{
    static readonly HttpClient client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<(string Body, string Problem)> GetJson(string source, string url, Action<HttpRequestMessage> authorize = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            authorize?.Invoke(request);
            using var response = await client.SendAsync(request);
            var body = response.Content == null ? "" : await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
                return (body, null);

            if ((int)response.StatusCode == 404)
                return ("", null);
            return (null, Describe(source, (int)response.StatusCode, body));
        }
        catch (Exception ex)
        {
            return (null, $"{source} did not answer ({ex.GetType().Name}: {ex.Message}).");
        }
    }

    internal static string Describe(string source, int status, string body)
    {
        switch (status)
        {
            case 401:
            case 403:
                return $"{source} rejected the API key (HTTP {status}).";
            case 402:
                return $"{source} has no credits left this month (HTTP 402).";
            case 429:
                return $"{source} rate limit reached (HTTP 429), try again later.";
            default:
                var snippet = (body ?? "").Replace("\r", "").Replace("\n", " ");
                if (snippet.Length > 200)
                    snippet = snippet.Substring(0, 200);
                return $"{source} answered HTTP {status}: {snippet}";
        }
    }

    public static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : (JsonElement?)null;

    public static string Str(JsonElement e, string name)
    {
        var v = Prop(e, name);
        if (v == null)
            return null;
        var s = v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString()
            : v.Value.ValueKind == JsonValueKind.Number ? v.Value.GetRawText()
            : null;
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static IEnumerable<JsonElement> Arr(JsonElement e, string name)
    {
        var v = Prop(e, name);
        return v != null && v.Value.ValueKind == JsonValueKind.Array ? v.Value.EnumerateArray() : Enumerable.Empty<JsonElement>();
    }

    public static string Join(string separator, params string[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    public static string NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
