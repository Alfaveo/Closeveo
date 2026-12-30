namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

public static class SystemTexts
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (string Text, DateTime At)> Cache = new ConcurrentDictionary<string, (string, DateTime)>();
    private static readonly ConcurrentDictionary<string, DateTime> WarnedAt = new ConcurrentDictionary<string, DateTime>();

    internal static Func<string, string> Override = null;

    public static string Get(AppDatabase db, DefaultPromptFor role)
    {
        if (role == null)
            return "";
        if (Override != null)
            return Override(role.Code) ?? "";

        var key = (TenantConfig.AmbientTenantId()?.ToString() ?? "-") + "|" + role.Code;
        if (Cache.TryGetValue(key, out var hit) && DateTime.Now - hit.At < CacheFor)
            return hit.Text;

        var text = "";
        if (db != null)
        {
            var prompt = PromptLookup.Live(PromptLookup.Resolve(db, role, null));
            text = (prompt?.Prompt ?? "").Trim();
            if (text.Length == 0 && (!WarnedAt.TryGetValue(role.Code, out var warned) || DateTime.Now - warned > TimeSpan.FromMinutes(10)))
            {
                WarnedAt[role.Code] = DateTime.Now;
                App.Log.Warning($"SystemTexts: no global prompt on the role {role.Code} - the block is left out of every call "
                    + "that uses it. Import it (tools/ai-gateway-poc/system-prompts) or create it in Prompt Settings.");
            }
            Cache[key] = (text, DateTime.Now);
        }
        return text;
    }

    private static readonly Regex Token = new Regex(@"\{\{\s*([a-z_]+)\s*\}\}", RegexOptions.Compiled);

    public static string Fill(string text, IDictionary<string, string> values)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var lines = new List<string>();
        foreach (var line in text.Replace("\r", "").Split('\n'))
        {
            var missing = false;
            var filled = Token.Replace(line, m =>
            {
                var key = m.Groups[1].Value;
                if (values != null && values.TryGetValue(key, out var value))
                {
                    if (string.IsNullOrWhiteSpace(value))
                        missing = true;
                    return (value ?? "").Trim();
                }
                return m.Value;
            });
            if (!missing)
                lines.Add(filled);
        }
        return string.Join("\n", lines).Trim();
    }

    public static string LineFor(string text, string code)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(code))
            return "";
        string fallback = "";
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var key = line.Substring(0, colon).Trim();
            var meaning = line.Substring(colon + 1).Trim();
            if (string.Equals(key, code, StringComparison.OrdinalIgnoreCase))
                return meaning;
            if (key == "*")
                fallback = meaning;
        }
        return fallback;
    }
}
