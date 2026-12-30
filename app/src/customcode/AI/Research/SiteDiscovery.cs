namespace Closeveo;

using System.Text.RegularExpressions;
using System.Threading;

public static class SiteDiscovery
{
    public sealed class Candidate
    {
        public string Url;
        public string Role;
        public string LinkText;
    }

    public sealed class Site
    {
        public string Home;
        public PageContent HomePage;
        public string Error;
        public List<Candidate> Pages = new List<Candidate>();
    }

    public const int MaxPages = 8;

    internal static readonly (string role, string[] words)[] Roles =
    {
        ("about", new[] { "o-nas", "onas", "o-firme", "o-spolecnosti", "o-spolocnosti", "about", "about-us", "uber-uns", "ueber-uns", "unternehmen", "firma", "company", "wir", "who-we-are", "kdo-jsme", "historie", "history" }),
        ("products", new[] { "produkty", "produkt", "products", "product", "produkte", "sluzby", "sluzba", "services", "service", "leistungen", "reseni", "riesenia", "solutions", "loesungen", "losungen", "portfolio", "sortiment", "nabidka", "angebot" }),
        ("pricing", new[] { "cenik", "ceny", "cennik", "pricing", "prices", "price", "preise", "tarify", "tarife" }),
        ("references", new[] { "reference", "references", "referenzen", "klienti", "zakaznici", "kunden", "customers", "clients", "case-studies", "case-study", "pripadove-studie", "projekty", "projects", "projekte" }),
        ("contact", new[] { "kontakt", "kontakty", "contact", "contacts", "contact-us" }),
        ("imprint", new[] { "impressum", "imprint", "legal-notice", "pravni-informace", "fakturacni-udaje", "firemni-udaje" }),
        ("careers", new[] { "kariera", "kariera", "careers", "career", "jobs", "karriere", "volna-mista", "pracovni-pozice" }),
    };

    private static readonly Regex Loc = new Regex(@"<loc>\s*([^<\s]+)\s*</loc>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static Site Discover(string url, CancellationToken cancel = default)
    {
        var site = new Site();
        if (!SsrfGuard.IsAllowedUrl(Normalize(url), out var start, out var reason))
        {
            site.Error = reason;
            return site;
        }
        var home = start.GetLeftPart(UriPartial.Authority) + "/";
        var fetched = HttpFetcher.Fetch(home, true, cancel);
        if (!fetched.Ok)
        {
            site.Error = Texts.Format(App.Translations.Research.HomePageUnreadable, home, fetched.Error);
            return site;
        }
        site.Home = fetched.FinalUrl ?? home;
        site.HomePage = HtmlToText.Parse(fetched.Body, site.Home);
        var hostOf = new Uri(site.Home).Host;

        var candidates = new List<(string url, string text)>();
        candidates.AddRange(site.HomePage.Links.Where(l => SameSite(l.url, hostOf)));
        foreach (var u in SitemapUrls(new Uri(site.Home), cancel))
            if (SameSite(u, hostOf) && candidates.All(c => c.url != u))
                candidates.Add((u, null));

        site.Pages = Pick(candidates);
        return site;
    }

    internal static List<Candidate> Pick(List<(string url, string text)> candidates)
    {
        var classified = candidates
            .Select(c => new Candidate { Url = c.url, LinkText = c.text, Role = RoleOf(c.url, c.text) })
            .Where(c => c.Role != null)
            .OrderBy(c => Array.FindIndex(Roles, r => r.role == c.Role))
            .ThenBy(c => new Uri(c.Url).AbsolutePath.Length)
            .ToList();

        var picked = new List<Candidate>();
        foreach (var group in classified.GroupBy(c => c.Role))
            picked.Add(group.First());
        foreach (var c in classified)
        {
            if (picked.Count >= MaxPages) break;
            if (!picked.Contains(c) && c.Role is "products" or "references" or "about")
                picked.Add(c);
        }
        return picked.Take(MaxPages).ToList();
    }

    internal static string RoleOf(string url, string linkText)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var path = Uri.UnescapeDataString(uri.AbsolutePath).ToLowerInvariant().Trim('/');
        if (path.Length == 0) return null;

        if (Regex.IsMatch(path, @"\.(pdf|jpg|jpeg|png|gif|zip|docx?|xlsx?)$") || Regex.IsMatch(path, @"(^|/)(blog|news|aktuality|novinky|clanky|tag|category)(/|$)"))
            return null;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Fold).ToList();
        var text = Fold((linkText ?? "").ToLowerInvariant().Replace(' ', '-'));
        foreach (var (role, words) in Roles)
            if (segments.Any(s => words.Contains(s)) || (text.Length > 0 && words.Contains(text)))
                return role;
        return null;
    }

    private static IEnumerable<string> SitemapUrls(Uri home, CancellationToken cancel)
    {
        var maps = RobotsTxt.SitemapsOf(home, cancel).Take(2).ToList();
        if (maps.Count == 0) maps.Add(home.GetLeftPart(UriPartial.Authority) + "/sitemap.xml");
        var urls = new List<string>();
        foreach (var map in maps)
        {
            var f = HttpFetcher.Fetch(map, true, cancel);
            if (!f.Ok) continue;
            var locs = Loc.Matches(f.Body).Select(m => m.Groups[1].Value).ToList();

            if (f.Body.IndexOf("<sitemapindex", StringComparison.OrdinalIgnoreCase) >= 0 && locs.Count > 0)
            {
                var child = HttpFetcher.Fetch(locs.FirstOrDefault(l => l.Contains("page", StringComparison.OrdinalIgnoreCase)) ?? locs[0], true, cancel);
                locs = child.Ok ? Loc.Matches(child.Body).Select(m => m.Groups[1].Value).ToList() : new List<string>();
            }
            urls.AddRange(locs.Take(500));
            if (urls.Count >= 500) break;
        }
        return urls;
    }

    private static bool SameSite(string url, string host) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && (u.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || StripWww(u.Host).Equals(StripWww(host), StringComparison.OrdinalIgnoreCase));

    private static string StripWww(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host.Substring(4) : host;

    public static string Normalize(string url)
    {
        var u = (url ?? "").Trim();
        if (u.Length > 0 && !u.Contains("://")) u = "https://" + u;
        return u;
    }

    internal static string Fold(string s)
    {
        var d = (s ?? "").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        return sb.ToString().Replace("ue", "u").Replace("oe", "o").Replace("ae", "a").ToLowerInvariant();
    }
}
