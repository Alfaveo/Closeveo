namespace Closeveo;

using System.Net.Http;
using System.Text.Json;

public static class CompaniesHouseLib
{
    public const string Source = "Companies House";
    public const string DefaultBaseUrl = "https://api.company-information.service.gov.uk";

    public static string NormalizeNumber(string number)
    {
        var s = (number ?? "").Replace(" ", "").Trim().ToUpperInvariant();
        if (s.Length > 0 && s.Length < 8 && s.All(char.IsDigit))
            s = s.PadLeft(8, '0');
        return s.Length == 8 && s.Skip(2).All(char.IsDigit) && s.Take(2).All(char.IsLetterOrDigit) ? s : null;
    }

    public static async Task<RegistryAnswer> ByNumber(RegistryEndpoint endpoint, string number)
    {
        if (!endpoint.HasKey)
            return RegistryAnswer.Failed(NoKey);
        var n = NormalizeNumber(number);
        if (n == null)
            return RegistryAnswer.Of(null);

        var (body, problem) = await RegistryHttp.GetJson(Source,
            endpoint.Url(DefaultBaseUrl, $"company/{Uri.EscapeDataString(n)}"), r => Authorize(r, endpoint));
        if (problem != null)
            return RegistryAnswer.Failed(problem);
        var hit = ParseProfile(body);
        return RegistryAnswer.Of(hit == null ? null : new[] { hit });
    }

    public static async Task<RegistryAnswer> SearchByName(RegistryEndpoint endpoint, string name, int limit)
    {
        if (!endpoint.HasKey)
            return RegistryAnswer.Failed(NoKey);
        if (string.IsNullOrWhiteSpace(name))
            return RegistryAnswer.Of(null);

        var (body, problem) = await RegistryHttp.GetJson(Source,
            endpoint.Url(DefaultBaseUrl, $"search/companies?q={Uri.EscapeDataString(name.Trim())}&items_per_page={Math.Max(1, limit)}"),
            r => Authorize(r, endpoint));
        if (problem != null)
            return RegistryAnswer.Failed(problem);
        return RegistryAnswer.Of(ParseSearch(body).Take(Math.Max(1, limit)));
    }

    const string NoKey = "Companies House has no API key (Feature CompanyRegistries -> CompaniesHouseApiKey).";

    static void Authorize(HttpRequestMessage request, RegistryEndpoint endpoint)
    {
        var token = Convert.ToBase64String(Encoding.ASCII.GetBytes(endpoint.ApiKey.Trim() + ":"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", token);
    }

    public static List<RegistryHit> ParseSearch(string json)
    {
        var hits = new List<RegistryHit>();
        if (string.IsNullOrWhiteSpace(json))
            return hits;

        using var doc = JsonDocument.Parse(json);
        foreach (var item in RegistryHttp.Arr(doc.RootElement, "items"))
        {
            var hit = Read(item, "title", "address");
            if (hit == null)
                continue;
            hit.Adress = RegistryHttp.Str(item, "address_snippet") ?? hit.Adress;
            hits.Add(hit);
        }
        return hits;
    }

    public static RegistryHit ParseProfile(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        using var doc = JsonDocument.Parse(json);
        return Read(doc.RootElement, "company_name", "registered_office_address");
    }

    static RegistryHit Read(JsonElement e, string nameField, string addressField)
    {
        var name = RegistryHttp.Str(e, nameField);
        var number = RegistryHttp.Str(e, "company_number");
        if (name == null || number == null)
            return null;

        var hit = new RegistryHit
        {
            Source = Source,
            Country = "GB",
            Name = name,
            ICO = number,
            Active = (RegistryHttp.Str(e, "company_status") ?? "active") == "active",
        };

        if (RegistryHttp.Prop(e, addressField) is JsonElement a)
        {
            var premises = RegistryHttp.Str(a, "premises");
            var line1 = RegistryHttp.Str(a, "address_line_1");
            var line2 = RegistryHttp.Str(a, "address_line_2");
            hit.Street = RegistryHttp.NullIfEmpty(RegistryHttp.Join(", ", RegistryHttp.Join(" ", premises, line1), line2));
            hit.City = RegistryHttp.Str(a, "locality");
            hit.ZIP = RegistryHttp.Str(a, "postal_code");
            hit.Adress = RegistryHttp.NullIfEmpty(RegistryHttp.Join(", ", hit.Street, hit.City, hit.ZIP));
        }
        return hit;
    }
}
