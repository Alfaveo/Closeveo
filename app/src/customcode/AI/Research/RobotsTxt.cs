namespace Closeveo;

using System.Collections.Concurrent;
using System.Threading;

public static class RobotsTxt
{
    public sealed class Rules
    {
        public List<(bool allow, string pattern)> Lines = new List<(bool, string)>();
        public List<string> Sitemaps = new List<string>();
        public bool DenyAll;

        public bool Allows(string pathAndQuery)
        {
            if (DenyAll)
                return false;
            var path = string.IsNullOrEmpty(pathAndQuery) ? "/" : pathAndQuery;
            (bool allow, int length) best = (true, -1);
            foreach (var (allow, pattern) in Lines)
            {
                if (pattern.Length == 0)
                    continue;
                if (!Matches(pattern, path))
                    continue;
                if (pattern.Length > best.length || (pattern.Length == best.length && allow))
                    best = (allow, pattern.Length);
            }
            return best.allow;
        }
    }

    private static readonly ConcurrentDictionary<string, (DateTime at, Rules rules)> Cache =
        new ConcurrentDictionary<string, (DateTime, Rules)>(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    public static bool IsAllowed(Uri uri, CancellationToken cancel = default) => For(uri, cancel).Allows(uri.PathAndQuery);

    public static IReadOnlyList<string> SitemapsOf(Uri uri, CancellationToken cancel = default) => For(uri, cancel).Sitemaps;

    internal static Rules For(Uri uri, CancellationToken cancel)
    {
        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (Cache.TryGetValue(origin, out var cached) && DateTime.UtcNow - cached.at < CacheFor)
            return cached.rules;

        var fetched = HttpFetcher.Fetch(origin + "/robots.txt", respectRobots: false, cancel);
        Rules rules;
        if (fetched.Ok)
            rules = Parse(fetched.Body, HttpFetcher.RobotsToken);
        else if (fetched.Status >= 400 && fetched.Status < 500)
            rules = new Rules();
        else
            rules = new Rules { DenyAll = true };
        Cache[origin] = (DateTime.UtcNow, rules);
        return rules;
    }

    public static Rules Parse(string text, string agentToken)
    {
        var groups = new List<(List<string> agents, List<(bool, string)> lines)>();
        var sitemaps = new List<string>();
        List<string> agents = null;
        List<(bool, string)> lines = null;
        var lastWasAgent = false;

        foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
        {
            var line = raw;
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line.Substring(0, hash);
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var field = line.Substring(0, colon).Trim().ToLowerInvariant();
            var value = line.Substring(colon + 1).Trim();

            switch (field)
            {
                case "user-agent":
                    if (!lastWasAgent)
                    {
                        agents = new List<string>();
                        lines = new List<(bool, string)>();
                        groups.Add((agents, lines));
                    }
                    agents.Add(value.ToLowerInvariant());
                    lastWasAgent = true;
                    break;
                case "allow":
                case "disallow":
                    lastWasAgent = false;
                    lines?.Add((field == "allow", value));
                    break;
                case "sitemap":
                    if (value.Length > 0) sitemaps.Add(value);
                    break;
                default:
                    lastWasAgent = false;
                    break;
            }
        }

        var token = (agentToken ?? "").ToLowerInvariant();
        var own = groups.Where(g => g.agents.Any(a => a != "*" && a.Length > 0 && token.Contains(a))).ToList();
        var chosen = own.Count > 0 ? own : groups.Where(g => g.agents.Contains("*")).ToList();
        var rules = new Rules { Sitemaps = sitemaps };
        foreach (var g in chosen)
            rules.Lines.AddRange(g.lines);
        return rules;
    }

    internal static bool Matches(string pattern, string path)
    {
        var anchored = pattern.EndsWith("$", StringComparison.Ordinal);
        var p = anchored ? pattern.Substring(0, pattern.Length - 1) : pattern;
        var parts = p.Split('*');
        if (!path.StartsWith(parts[0], StringComparison.Ordinal))
            return false;
        var pos = parts[0].Length;
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length == 0)
            {
                if (i == parts.Length - 1) return true;
                continue;
            }
            var at = i == parts.Length - 1 && anchored
                ? (path.EndsWith(parts[i], StringComparison.Ordinal) && path.Length - parts[i].Length >= pos ? path.Length - parts[i].Length : -1)
                : path.IndexOf(parts[i], pos, StringComparison.Ordinal);
            if (at < 0) return false;
            pos = at + parts[i].Length;
        }
        return !anchored || pos == path.Length;
    }

    internal static void ClearCache() => Cache.Clear();
    internal static void Seed(string origin, Rules rules) => Cache[origin] = (DateTime.UtcNow, rules);
}
