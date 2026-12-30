namespace Closeveo;

using System.Text.Json;

public static class ResearchTools
{
    public const string RegistryLookupName = "registry_lookup";
    public const string DiscoverSiteName = "discover_site";
    public const string FetchUrlName = "fetch_url";
    public const string WebSearchName = "web_search";

    public const int PageChars = 12_000;

    public static IReadOnlyList<ITool> All(ResearchConfig.Settings settings) => new ITool[]
    {
        new RegistryLookup(), new DiscoverSite(), new FetchUrl(), new WebSearch(settings?.SearchTool),
    };

    private static string Arg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()?.Trim() : null;

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    public sealed class RegistryLookup : ITool
    {
        public string Name => RegistryLookupName;
        public string Description =>
            "Looks a company up in the official business register of its country (CZ ARES, SK RPO, DE OpenRegister, GB Companies House) "
            + "by registration number (preferred) or by exact name. Returns name, address, registration and VAT numbers, web.";
        public string ParametersSchema => """
            {"type":"object","properties":{
              "country":{"type":"string","description":"ISO 3166-1 alpha-2: CZ, SK, DE or GB"},
              "id":{"type":"string","description":"Registration number (IČO in CZ/SK, company number in GB, register id in DE)"},
              "name":{"type":"string","description":"Company name, when the number is unknown"}},
             "required":["country"]}
            """;

        public ToolResult Execute(ToolContext context, JsonElement args)
        {
            var country = (Arg(args, "country") ?? "").ToUpperInvariant();
            if (country == "UK") country = "GB";
            if (!CompanyRegistry.Supports(country))
                return ToolResult.Error($"no register for country '{country}' (supported: {string.Join(", ", CompanyRegistry.SupportedCountries)})");
            var id = Arg(args, "id");
            var name = Arg(args, "name");
            if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name))
                return ToolResult.Error("give an id or a name");

            var settings = CompanyRegistryActions.Settings();

            var answer = !string.IsNullOrEmpty(id)
                ? Wait(CompanyRegistry.LookupById(settings, country, country == "DE" ? null : id, country == "DE" ? id : null))
                : Wait(CompanyRegistry.SearchByName(settings, country, name, 5));
            if (answer.Problem != null)
                return ToolResult.Error($"the register could not be asked: {answer.Problem}");
            return ToolResult.Ok(new
            {
                source = "register",
                hits = answer.Hits.Take(5).Select(h => new
                {
                    register = h.Source,
                    country = h.Country,
                    name = h.Name,
                    id = h.ICO,
                    registryId = h.RegistryId,
                    vat = h.VAT,
                    address = h.Adress,
                    street = h.Street,
                    houseNumber = h.HomeNumber,
                    city = h.City,
                    zip = h.ZIP,
                    web = h.Web,
                    active = h.Active,
                }),
            }).WithSources(answer.Hits.Count > 0 ? new[] { FactSheet.RegisterSource } : null);
        }
    }

    public sealed class DiscoverSite : ITool
    {
        public string Name => DiscoverSiteName;
        public string Description =>
            "Reads the home page of a company web site and lists up to 8 pages worth reading by role "
            + "(about, products, pricing, references, contact, imprint, careers). Returns the home page title, description, headings, logo and colours.";
        public string ParametersSchema => """
            {"type":"object","properties":{"url":{"type":"string","description":"The web address of the company, e.g. viel-werk.de"}},"required":["url"]}
            """;

        public ToolResult Execute(ToolContext context, JsonElement args)
        {
            var url = Arg(args, "url");
            if (string.IsNullOrEmpty(url))
                return ToolResult.Error("give the url");
            var site = SiteDiscovery.Discover(url, context.Cancel);
            if (site.Error != null)
                return ToolResult.Error(site.Error);
            var home = site.HomePage;
            return ToolResult.Ok(new
            {
                source = site.Home,
                untrusted = true,
                home = new
                {
                    title = home.Title,
                    description = home.Description,
                    siteName = home.SiteName,
                    language = home.Language,
                    headings = home.Headings.Take(15),
                    logo = home.LogoUrls.Take(3),
                    themeColor = home.ThemeColor,
                    colors = home.Colors,
                    text = Cut(home.Text, 4000),
                },
                pages = site.Pages.Select(p => new { role = p.Role, url = p.Url, linkText = p.LinkText }),
            }).WithSources(new[] { site.Home });
        }
    }

    public sealed class FetchUrl : ITool
    {
        public string Name => FetchUrlName;
        public string Description =>
            "Reads one public web page and returns its title, description, headings and text (up to 12000 characters).";
        public string ParametersSchema => """
            {"type":"object","properties":{"url":{"type":"string","description":"An http(s) address"}},"required":["url"]}
            """;

        public ToolResult Execute(ToolContext context, JsonElement args)
        {
            var url = SiteDiscovery.Normalize(Arg(args, "url"));
            var fetched = HttpFetcher.Fetch(url, true, context.Cancel);
            if (!fetched.Ok)
                return ToolResult.Error($"{url}: {fetched.Error}");
            var page = HtmlToText.Parse(fetched.Body, fetched.FinalUrl, PageChars);
            return ToolResult.Ok(new
            {
                source = fetched.FinalUrl,
                untrusted = true,
                title = page.Title,
                description = page.Description,
                language = page.Language,
                headings = page.Headings.Take(20),
                text = page.Text,
                truncated = page.TextTruncated || fetched.Truncated,
            }).WithSources(new[] { fetched.FinalUrl });
        }
    }

    public sealed class WebSearch : ITool
    {
        private readonly string tool;
        public WebSearch(string searchTool) => tool = searchTool;

        public string Name => WebSearchName;
        public string Description =>
            "Searches the web for facts about a COMPANY (its name, domain, registration number, field). "
            + "Never put a person's name, e-mail or phone in the query. Returns titles, addresses and snippets.";
        public string ParametersSchema => """
            {"type":"object","properties":{
              "query":{"type":"string"},
              "country":{"type":"string","description":"ISO 3166-1 alpha-2 to prefer results from"},
              "site":{"type":"string","description":"Optional domain to search within, e.g. linkedin.com"}},
             "required":["query"]}
            """;

        public ToolResult Execute(ToolContext context, JsonElement args)
        {
            var query = Arg(args, "query");
            var refused = QueryGuard.Check(query, context.PersonNames);
            if (refused != null)
                return ToolResult.Error(refused);
            var site = Arg(args, "site");
            var r = GatewaySearch.Search(tool, query, Arg(args, "country"), 8, string.IsNullOrEmpty(site) ? null : new[] { site });
            if (!r.Ok)
                return ToolResult.Error(r.Error);
            return ToolResult.Ok(new
            {
                source = "web search",
                untrusted = true,
                results = r.Hits.Select(h => new { title = h.Title, url = h.Url, snippet = h.Snippet, date = h.Date }),
            }).WithSources(r.Hits.Select(h => h.Url));
        }
    }

    private static string Cut(string s, int max) => s == null ? null : s.Length <= max ? s : s.Substring(0, max) + " …";
}
