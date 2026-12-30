namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Jetveo.Runtime.Api.Localization;

public static class HtmlBoxStyles
{
    private static readonly Regex StyleBlock = new Regex(@"<style\b[^>]*>(?<css>.*?)</style\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex LinkTag = new Regex(@"<link\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Html(string html, string scope)
    {
        html = LinkTag.Replace(StyleBlock.Replace(html ?? "", ""), "");
        return "<div class=\"" + scope + "\">" + InlineStyles.ToClasses(html, "s") + "</div>";
    }

    public static string Css(string html, string scope, string extraCss = null)
    {
        html ??= "";
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(extraCss)) sb.Append(extraCss).Append('\n');
        foreach (Match m in StyleBlock.Matches(html))
            sb.Append(m.Groups["css"].Value).Append('\n');
        sb.Append(InlineStyles.Rules(html, "s", "." + scope));

        sb.Append(".").Append(scope).Append(",.").Append(scope).Append(" *{font-family:inherit!important}\n");

        return ThemeCss.Apply(sb.ToString());
    }

    private sealed class Entry { public DateTime At; public string Html = ""; }
    private static readonly ConcurrentDictionary<string, Entry> Memo = new ConcurrentDictionary<string, Entry>();
    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(5);

    public static string Render(string key, Func<string> render)
    {
        var html = render() ?? "";
        Memo[key] = new Entry { At = DateTime.UtcNow, Html = html };
        Sweep();
        return html;
    }

    public static string Remembered(string key, Func<string> render)
    {
        if (Memo.TryGetValue(key, out var e) && DateTime.UtcNow - e.At < Keep)
            return e.Html;
        return Render(key, render);
    }

    public static string Key(IBusinessContext ctx, string box, object part = null)
        => box + "|" + (ctx?.User?.Id.ToString() ?? "") + "|" + (part?.ToString() ?? "");

    private static void Sweep()
    {
        if (Memo.Count < 200) return;
        var now = DateTime.UtcNow;
        foreach (var kv in Memo)
            if (now - kv.Value.At > Keep) Memo.TryRemove(kv.Key, out _);
    }

    private sealed class Half { public bool ForCss; public DateTime At; public string Html = ""; }

    private static readonly ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, Half>> HalvesOfRequest
        = new ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, Half>>();

    public static string Html(AppDatabase db, IBusinessContext ctx, string scope, object record, Func<string> render)
        => Html(Paired(db, ctx, scope, record, false, render), scope);

    public static string Css(AppDatabase db, IBusinessContext ctx, string scope, object record, Func<string> render)
        => Css(Paired(db, ctx, scope, record, true, render), scope);

    internal static string Paired(AppDatabase db, IBusinessContext ctx, string scope, object record, bool css, Func<string> render)
    {
        if (db == null) return render() ?? "";
        var halves = HalvesOfRequest.GetOrCreateValue(db);
        var key = Key(ctx, scope, record) + "|" + LocalizationContext.CurrentLanguage + "|" + LocalizationContext.CurrentCulture?.Name;
        if (halves.TryRemove(key, out var half) && half.ForCss == css && DateTime.UtcNow - half.At < TenantContext.RequestKeep)
            return half.Html;
        var html = render() ?? "";
        halves[key] = new Half { ForCss = !css, At = DateTime.UtcNow, Html = html };
        return html;
    }
}
