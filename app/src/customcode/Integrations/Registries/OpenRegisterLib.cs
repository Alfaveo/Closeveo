namespace Closeveo;

using System.Net.Http;
using System.Text.Json;

public static class OpenRegisterLib
{
    public const string Source = "OpenRegister";
    public const string DefaultBaseUrl = "https://api.openregister.de";

    public static bool IsCompanyId(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Trim().StartsWith("DE-", StringComparison.OrdinalIgnoreCase);

    public static async Task<RegistryAnswer> SearchByName(RegistryEndpoint endpoint, string name, int limit)
    {
        if (!endpoint.HasKey)
            return RegistryAnswer.Failed(NoKey);
        if (string.IsNullOrWhiteSpace(name))
            return RegistryAnswer.Of(null);

        var (body, problem) = await RegistryHttp.GetJson(Source,
            endpoint.Url(DefaultBaseUrl, $"v1/autocomplete/company?query={Uri.EscapeDataString(name.Trim())}"),
            r => Authorize(r, endpoint));
        if (problem != null)
            return RegistryAnswer.Failed(problem);
        return RegistryAnswer.Of(ParseSearch(body).Take(Math.Max(1, limit)));
    }

    public static async Task<RegistryAnswer> ById(RegistryEndpoint endpoint, string companyId)
    {
        if (!endpoint.HasKey)
            return RegistryAnswer.Failed(NoKey);
        if (!IsCompanyId(companyId))
            return RegistryAnswer.Of(null);

        var (body, problem) = await RegistryHttp.GetJson(Source,
            endpoint.Url(DefaultBaseUrl, $"v1/company/{Uri.EscapeDataString(companyId.Trim())}"),
            r => Authorize(r, endpoint));
        if (problem != null)
            return RegistryAnswer.Failed(problem);
        var hit = ParseCompany(body);
        return RegistryAnswer.Of(hit == null ? null : new[] { hit });
    }

    const string NoKey = "OpenRegister has no API key (Feature CompanyRegistries -> OpenRegisterApiKey).";

    static void Authorize(HttpRequestMessage request, RegistryEndpoint endpoint) =>
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", endpoint.ApiKey.Trim());

    public static List<RegistryHit> ParseSearch(string json)
    {
        var hits = new List<RegistryHit>();
        if (string.IsNullOrWhiteSpace(json))
            return hits;

        using var doc = JsonDocument.Parse(json);
        foreach (var r in RegistryHttp.Arr(doc.RootElement, "results"))
        {
            var hit = new RegistryHit
            {
                Source = Source,
                Country = RegistryHttp.Str(r, "country") ?? "DE",
                RegistryId = RegistryHttp.Str(r, "company_id"),
                Name = RegistryHttp.Str(r, "name"),
                CourtMark = CourtMark(RegistryHttp.Str(r, "register_type"), RegistryHttp.Str(r, "register_number"), RegistryHttp.Str(r, "register_court")),
                Active = !(RegistryHttp.Prop(r, "active") is JsonElement a && a.ValueKind == JsonValueKind.False),
            };
            if (RegistryHttp.Prop(r, "address") is JsonElement address)
                ReadAddress(hit, address);
            if (hit.Name != null && hit.RegistryId != null)
                hits.Add(hit);
        }
        return hits;
    }

    public static RegistryHit ParseCompany(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var c = doc.RootElement;
        var id = RegistryHttp.Str(c, "id");
        var name = RegistryHttp.Prop(c, "name") is JsonElement n
            ? (n.ValueKind == JsonValueKind.String ? RegistryHttp.NullIfEmpty(n.GetString()) : RegistryHttp.Str(n, "name"))
            : null;
        if (id == null || name == null)
            return null;

        var hit = new RegistryHit
        {
            Source = Source,
            Country = "DE",
            RegistryId = id,
            Name = name,
            Active = (RegistryHttp.Str(c, "status") ?? "active") == "active",
        };
        if (RegistryHttp.Prop(c, "address") is JsonElement address)
            ReadAddress(hit, address);
        if (RegistryHttp.Prop(c, "register") is JsonElement reg)
            hit.CourtMark = CourtMark(RegistryHttp.Str(reg, "register_type"), RegistryHttp.Str(reg, "register_number"), RegistryHttp.Str(reg, "register_court"));
        if (RegistryHttp.Prop(c, "contact") is JsonElement contact)
        {
            hit.VAT = RegistryHttp.Str(contact, "vat_id")?.Replace(" ", "").ToUpperInvariant();
            hit.Web = RegistryHttp.Str(contact, "website_url");
        }
        return hit;
    }

    static void ReadAddress(RegistryHit hit, JsonElement a)
    {

        hit.Street = RegistryHttp.Str(a, "street");
        hit.City = RegistryHttp.Str(a, "city");
        hit.ZIP = RegistryHttp.Str(a, "postal_code");
        hit.Country = RegistryHttp.Str(a, "country") ?? hit.Country;
        hit.Adress = RegistryHttp.Str(a, "formatted_value")
            ?? RegistryHttp.NullIfEmpty(RegistryHttp.Join(", ", hit.Street, RegistryHttp.Join(" ", hit.ZIP, hit.City)));
    }

    internal static string CourtMark(string type, string number, string court)
    {
        var register = RegistryHttp.Join(" ", type, number);
        if (register.Length == 0)
            return null;
        return string.IsNullOrWhiteSpace(court) ? register : $"Amtsgericht {court.Trim()}, {register}";
    }
}
