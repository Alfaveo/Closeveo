namespace Closeveo;

using System.Net.Http.Json;
using System.Net.Http;

public class Sidlo
{
    public string nazevStatu { get; set; }
    public string nazevKraje { get; set; }
    public string nazevOkresu { get; set; }
    public string nazevObce { get; set; }
    public string nazevUlice { get; set; }
    public int cisloDomovni { get; set; }
    public int cisloOrientacni { get; set; }
    public string nazevMestskehoObvodu { get; set; }
    public string kodStatu { get; set; }
    public int psc { get; set; }
    public string textovaAdresa { get; set; }

}

public class SubjektApiResponse
{
    public string Ico { get; set; }
    public string ObchodniJmeno { get; set; }
    public DateTime DatumVzniku { get; set; }
    public Sidlo sidlo { get; set; }
    public List<DalsiUdaje> dalsiUdaje { get; set; }
    public string dic { get; set; }
}

public class DalsiUdaje
{
    public string spisovaZnacka { get; set; }
    public string pravniForma { get; set; }
}

public record SubjectSearchApiResponse
{
    public int PocetCelkem { get; set; }
    public List<SubjektApiResponse> EkonomickeSubjekty { get; set; }
}

public class AresLib
{
    static readonly HttpClient sharedClient = new()
    {
        BaseAddress = new Uri("https://ares.gov.cz"),
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders =
        {
            { "Accept", "application/json" }
        }
    };

    public static bool IsValidIco(string ico)
    {
        var s = (ico ?? "").Trim();
        return s.Length == 8 && s.All(char.IsDigit);
    }

    public static async Task<SubjektApiResponse> GetSubjectByIco(string ico, string baseUrl = null)
    {
        var normalized = (ico ?? "").Trim();

        if (!IsValidIco(normalized))
        {
            App.Log.Warning($"ARES: '{ico}' is not a valid IČO (8 digits expected), not querying.");
            return null;
        }

        using (var response = await sharedClient.GetAsync(Path(baseUrl, $"ekonomicke-subjekty-v-be/rest/ekonomicke-subjekty/{Uri.EscapeDataString(normalized)}")))
        {
            if (!IsResponseOk(response))
            {
                App.Log.Error(await GetErrorMessage(response));
                return null;
            }

            return await response.Content.ReadFromJsonAsync<SubjektApiResponse>();
        }
    }

    public static async Task<List<SubjektApiResponse>> SearchSubjectsByName(string query, int limit = 10, string baseUrl = null)
    {

        var body = System.Text.Json.JsonSerializer.Serialize(new
        {
            start = 0,
            pocet = limit,
            obchodniJmeno = query ?? ""
        });

        HttpContent content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response =
            await sharedClient.PostAsync(Path(baseUrl, "ekonomicke-subjekty-v-be/rest/ekonomicke-subjekty/vyhledat"), content);

        if (!IsResponseOk(response))
        {
            App.Log.Error(await GetErrorMessage(response));
            return null;
        }

        var subjects = await response.Content.ReadFromJsonAsync<SubjectSearchApiResponse>();

        if (subjects != null)
        {
            return subjects.EkonomickeSubjekty;
        }

        return null;
    }

    public sealed class AresSubjectValues
    {
        public string Name { get; set; }
        public string ICO { get; set; }
        public string Adress { get; set; }
        public string Street { get; set; }
        public string City { get; set; }
        public string ZIP { get; set; }
        public string Country { get; set; }
        public string HomeNumber { get; set; }
        public string ReferenceNumber { get; set; }
        public string MunicipalDistrict { get; set; }
        public string VAT { get; set; }
        public string CourtMark { get; set; }
    }

    public static AresSubjectValues ReadSubject(SubjektApiResponse subject)
    {
        if (subject == null)
            return null;

        var sidlo = subject.sidlo;

        string courtMark = null;
        foreach (var udaj in subject.dalsiUdaje ?? new List<DalsiUdaje>())
        {
            if (!string.IsNullOrEmpty(udaj?.spisovaZnacka))
                courtMark = udaj.spisovaZnacka;
        }

        return new AresSubjectValues
        {
            Name = subject.ObchodniJmeno,
            ICO = subject.Ico,
            Adress = sidlo?.textovaAdresa,
            Street = sidlo?.nazevUlice,
            City = sidlo?.nazevObce,
            ZIP = sidlo != null && sidlo.psc > 0 ? sidlo.psc.ToString() : null,
            Country = sidlo?.kodStatu,
            HomeNumber = sidlo != null && sidlo.cisloDomovni > 0 ? sidlo.cisloDomovni.ToString() : null,
            ReferenceNumber = sidlo != null && sidlo.cisloOrientacni > 0 ? sidlo.cisloOrientacni.ToString() : null,
            MunicipalDistrict = sidlo?.nazevMestskehoObvodu,
            VAT = subject.dic,
            CourtMark = courtMark,
        };
    }

    private static string Path(string baseUrl, string path) =>
        string.IsNullOrWhiteSpace(baseUrl) ? path : baseUrl.Trim().TrimEnd('/') + "/" + path;

    private static bool IsResponseOk(HttpResponseMessage response) => response.Content != null && response.IsSuccessStatusCode &&
        response.Content.Headers?.ContentType?.MediaType == "application/json";

    private static async Task<string> GetErrorMessage(HttpResponseMessage response)
    {
        var responseString = "";
        try
        {
            responseString = await response.Content.ReadAsStringAsync();
        }
        catch
        { }

        return $"Invalid response from ARES: HTTP status code {response.StatusCode}, URL {response.RequestMessage.RequestUri}, response:\n{responseString}";
    }
}
