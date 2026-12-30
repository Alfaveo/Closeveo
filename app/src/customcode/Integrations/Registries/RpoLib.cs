namespace Closeveo;

using System.Text.Json;

public static class RpoLib
{
    public const string Source = "RPO";
    public const string DefaultBaseUrl = "https://api.statistics.sk";

    public static async Task<RegistryAnswer> ByIco(RegistryEndpoint endpoint, string ico)
    {
        var normalized = (ico ?? "").Replace(" ", "").Trim();
        if (!AresLib.IsValidIco(normalized))
            return RegistryAnswer.Of(null);

        var (body, problem) = await RegistryHttp.GetJson(Source,
            endpoint.Url(DefaultBaseUrl, $"rpo/v1/search?identifier={Uri.EscapeDataString(normalized)}&onlyActive=true"));
        if (problem != null)
            return RegistryAnswer.Failed(problem);

        return RegistryAnswer.Of(Parse(body).Where(h => h.ICO == normalized));
    }

    public static async Task<RegistryAnswer> SearchByName(RegistryEndpoint endpoint, string name, int limit)
    {

        var query = SearchTerm(name);
        if (query.Length == 0)
            return RegistryAnswer.Of(null);

        var (body, problem) = await RegistryHttp.GetJson(Source,
            endpoint.Url(DefaultBaseUrl, $"rpo/v1/search?fullName={Uri.EscapeDataString(query)}&onlyActive=true"));
        if (problem != null)
            return RegistryAnswer.Failed(problem);
        return RegistryAnswer.Of(Parse(body).Take(Math.Max(1, limit)));
    }

    internal static string SearchTerm(string name)
    {
        var bare = InquiryIdentityUtils.WithoutLegalForm(InquiryIdentityUtils.NormalizeCompanyName(name));
        if (bare.Length == 0)
            return "";

        var words = System.Text.RegularExpressions.Regex.Split((name ?? "").Trim(), @"[^\p{L}\p{N}]+")
            .Where(w => w.Length > 0).ToList();
        return string.Join(" ", words.Take(bare.Split(' ').Length));
    }

    public static List<RegistryHit> Parse(string json)
    {
        var hits = new List<RegistryHit>();
        if (string.IsNullOrWhiteSpace(json))
            return hits;

        using var doc = JsonDocument.Parse(json);
        foreach (var r in RegistryHttp.Arr(doc.RootElement, "results"))
        {
            var hit = Read(r);
            if (hit != null)
                hits.Add(hit);
        }
        return hits;
    }

    static RegistryHit Read(JsonElement r)
    {
        var name = Current(r, "fullNames");
        var ico = Current(r, "identifiers");
        if (name == null || ico == null)
            return null;

        var hit = new RegistryHit
        {
            Source = Source,
            Country = "SK",
            Name = RegistryHttp.Str(name.Value, "value"),
            ICO = RegistryHttp.Str(ico.Value, "value"),
            Active = RegistryHttp.Str(r, "termination") == null,
        };

        var address = Current(r, "addresses");
        if (address != null)
        {
            var a = address.Value;
            var street = RegistryHttp.Str(a, "street");
            var regNumber = RegistryHttp.Str(a, "regNumber");
            if (regNumber == "0")
                regNumber = null;
            var building = RegistryHttp.Str(a, "buildingNumber");
            var zip = RegistryHttp.Arr(a, "postalCodes").Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() : null)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            var municipality = RegistryHttp.Prop(a, "municipality") is JsonElement m ? RegistryHttp.Str(m, "value") : null;
            var country = RegistryHttp.Prop(a, "country") is JsonElement c ? CountryFromNumeric(RegistryHttp.Str(c, "code")) : null;

            var number = RegistryHttp.Join("/", regNumber, building);
            hit.Street = street;
            hit.HomeNumber = regNumber;
            hit.ReferenceNumber = building;
            hit.ZIP = zip?.Replace(" ", "");
            hit.City = municipality;
            if (country != null)
                hit.Country = country;
            hit.Adress = RegistryHttp.Join(", ",
                RegistryHttp.Join(" ", street ?? (number.Length > 0 ? municipality : null), number),
                RegistryHttp.Join(" ", FormatZip(hit.ZIP), municipality));
        }

        if (RegistryHttp.Prop(r, "sourceRegister") is JsonElement src)
        {
            var kind = RegistryHttp.Prop(src, "value") is JsonElement k ? RegistryHttp.Str(k, "code") : null;
            if (kind == "1")
            {
                var number = Current(src, "registrationNumbers");
                var office = Current(src, "registrationOffices");
                var mark = RegistryHttp.Join(", ",
                    number != null ? RegistryHttp.Str(number.Value, "value") : null,
                    office != null ? RegistryHttp.Str(office.Value, "value") : null);
                hit.CourtMark = RegistryHttp.NullIfEmpty(mark);
            }
        }

        return hit;
    }

    static JsonElement? Current(JsonElement e, string name)
    {
        JsonElement? current = null;
        foreach (var item in RegistryHttp.Arr(e, name))
            if (RegistryHttp.Str(item, "validTo") == null)
                current = item;
        return current;
    }

    static string FormatZip(string zip) =>
        zip != null && zip.Length == 5 && zip.All(char.IsDigit) ? zip.Substring(0, 3) + " " + zip.Substring(3) : zip;

    static string CountryFromNumeric(string code)
    {
        switch ((code ?? "").TrimStart('0'))
        {
            case "703": return "SK";
            case "203": return "CZ";
            case "276": return "DE";
            case "40": return "AT";
            case "348": return "HU";
            case "616": return "PL";
            case "826": return "GB";
            default: return null;
        }
    }
}
