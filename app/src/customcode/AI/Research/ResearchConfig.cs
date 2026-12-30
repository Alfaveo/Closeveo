namespace Closeveo;

public static class ResearchConfig
{
    public sealed class Settings
    {
        public bool Enabled = true;

        public string SearchTool = "brave-search";
        public int MaxRunsPerDay = 40;
        public int MaxSearchesPerRun = 6;
        public int MaxFetchesPerRun = 12;
        public int MaxTurnsPerRun = 8;
        public int MaxSecondsPerRun = 240;

        public ToolBudget Budget() => new ToolBudget
        {
            MaxTurns = Math.Max(2, MaxTurnsPerRun),
            MaxDuration = TimeSpan.FromSeconds(Math.Max(30, MaxSecondsPerRun)),
            MaxCallsPerTool = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [ResearchTools.WebSearchName] = Math.Max(0, MaxSearchesPerRun),
                [ResearchTools.FetchUrlName] = Math.Max(0, MaxFetchesPerRun),
                [ResearchTools.DiscoverSiteName] = 2,
                [ResearchTools.RegistryLookupName] = 4,
            },
        };
    }

    internal static Func<Settings> Load = FromTenant;

    private static Settings FromTenant()
    {
        var row = TenantConfig.RowOf(TenantConfig.AmbientTenantId(), TenantConfig.Research);
        var d = new Settings();
        int Limit(string name, int fallback) => int.TryParse(row.Opt(name), out var v) && v > 0 ? v : fallback;
        return new Settings
        {
            Enabled = row.Exists && row.Enabled,
            SearchTool = string.IsNullOrWhiteSpace(row.Opt("searchTool")) ? null : row.Opt("searchTool").Trim(),
            MaxRunsPerDay = Limit("maxRunsPerDay", d.MaxRunsPerDay),
            MaxSearchesPerRun = Limit("maxSearchesPerRun", d.MaxSearchesPerRun),
            MaxFetchesPerRun = Limit("maxFetchesPerRun", d.MaxFetchesPerRun),
            MaxTurnsPerRun = Limit("maxTurnsPerRun", d.MaxTurnsPerRun),
            MaxSecondsPerRun = Limit("maxSecondsPerRun", d.MaxSecondsPerRun),
        };
    }

    public static Settings Current()
    {
        try { return Load() ?? new Settings(); }
        catch (Exception ex)
        {
            App.Log.Warning($"ResearchConfig: the settings could not be read ({ex.Message}) - the default limits apply.");
            return new Settings();
        }
    }
}
