namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public interface ITenantPayload
{
    Guid? TenantId { get; }
}

public sealed class TenantPayload : ITenantPayload
{
    public TenantPayload(Guid tenantId, string tenantCode, Guid? tokenId)
    {
        TenantId = tenantId;
        TenantCode = tenantCode ?? "";
        TokenId = tokenId;
    }

    public Guid? TenantId { get; }
    public string TenantCode { get; }

    public Guid? TokenId { get; }
}

public static class TenantContext
{

    public static bool NoTenantYet(AppDatabase db) => db != null && !db.TenantSet.Any();

    public static Tenant OfRequest(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null || ctx?.User == null)
            return Current(db, ctx);
        var memo = TenantOfRequest.GetOrCreateValue(db);
        if (memo.TryGetValue(ctx.User.Id, out var hit) && DateTime.UtcNow - hit.At < RequestKeep)
            return hit.Tenant;
        var tenant = Current(db, ctx);
        memo[ctx.User.Id] = (tenant, DateTime.UtcNow);
        return tenant;
    }

    internal static readonly TimeSpan RequestKeep = TimeSpan.FromSeconds(5);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<Guid, (Tenant Tenant, DateTime At)>> TenantOfRequest
        = new System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<Guid, (Tenant Tenant, DateTime At)>>();

    public static bool IsTechnical(IBusinessContext ctx) => ctx?.User != null && ctx.User.Type == BusinessUserType.TechnicalUser;

    public static AppUser AppUserOf(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null || ctx?.User == null || IsTechnical(ctx))
            return null;
        return db.AppUserSet.FirstOrDefault(u => u.Account == ctx.User);
    }

    public static Tenant Current(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null || ctx?.User == null)
            return null;
        AmbientUser.Remember(ctx);
        TenantConfig.Warm(db);
        if (IsTechnical(ctx))
        {
            if (ctx.User.Payload is ITenantPayload p && p.TenantId.HasValue)
            {
                var id = p.TenantId.Value;
                var byPayload = db.TenantSet.FirstOrDefault(t => t.Id == id);
                return byPayload != null && byPayload.Active ? byPayload : null;
            }
            var ambient = TenantRun.Ambient(db);
            if (ambient != null)
                return ambient.Active ? ambient : null;
            return null;
        }

        var memberships = ActiveMemberships(db, ctx);
        Tenant chosen = null;
        if (memberships.Count > 0)
        {
            var current = AppUserOf(db, ctx)?.CurrentTenant;
            chosen = current != null && memberships.Any(m => m.Tenant.Id == current.Id)
                ? current
                : memberships.Select(m => m.Tenant).OrderBy(t => t.Code, StringComparer.Ordinal).First();
        }

        TenantConfig.RememberCurrent(ctx.User.Id, chosen);
        return chosen;
    }

    public static IReadOnlyList<Tenant> Mine(AppDatabase db, IBusinessContext ctx)
    {
        if (IsTechnical(ctx))
        {
            var t = Current(db, ctx);
            return t == null ? new List<Tenant>() : new List<Tenant> { t };
        }
        return ActiveMemberships(db, ctx).Select(m => m.Tenant).OrderBy(t => t.Code, StringComparer.Ordinal).ToList();
    }

    public static TenantMembership Membership(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        if (db == null || tenant == null || ctx?.User == null || IsTechnical(ctx))
            return null;
        var user = ctx.User;
        var id = tenant.Id;
        var now = DateTime.Now;
        return db.TenantMembershipSet.FirstOrDefault(m => m.Active && m.Tenant.Id == id && m.User.Account == user && (m.ExpiresAt == null || m.ExpiresAt > now));
    }

    public static Tenant RequireCurrent(AppDatabase db, IBusinessContext ctx)
    {
        var t = Current(db, ctx);
        if (t == null)
            throw new BusinessException(App.Translations.Tenancy.ChooseTenantYouMemberAny);
        return t;
    }

    public static Tenant ForNew(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null)
            return null;

        var ambient = TenantRun.Ambient(db);
        if (ambient != null)
            return ambient.Active ? ambient : null;
        return Current(db, ctx);
    }

    public static bool IsMemberOf(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        if (tenant == null || ctx?.User == null)
            return false;
        if (IsTechnical(ctx))
        {
            var t = Current(db, ctx);
            return t != null && t.Id == tenant.Id;
        }
        return Membership(db, ctx, tenant) != null && tenant.Active;
    }

    private static List<TenantMembership> ActiveMemberships(AppDatabase db, IBusinessContext ctx)
    {
        var user = ctx.User;
        var now = DateTime.Now;
        return db.TenantMembershipSet.Where(m => m.Active && m.User.Account == user && m.Tenant.Active && (m.ExpiresAt == null || m.ExpiresAt > now)).ToList();
    }
}

public static class Texts
{

    public static string Format(string pattern, params object[] args) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern ?? "", args ?? Array.Empty<object>());

    public static Jetveo.Runtime.Api.Localization.FrameworkLanguage? LanguageOf(Tenant tenant)
    {
        var code = (tenant?.DefaultLanguage ?? "").Trim().ToLowerInvariant();
        if (code.Length < 2)
            return null;
        code = code.Substring(0, 2);
        if (code == "cz")
            code = "cs";
        return Enum.TryParse<Jetveo.Runtime.Api.Localization.FrameworkLanguage>(code, out var language) ? language : null;
    }

    public static string In(Tenant tenant, Func<string> text)
    {
        using (For(tenant))
            return text();
    }

    public static string InLanguage(string code, Func<string> text)
    {
        var c = (code ?? "").Trim().ToLowerInvariant();
        if (c == "cz") c = "cs";
        if (c.Length >= 2 && Enum.TryParse<Jetveo.Runtime.Api.Localization.FrameworkLanguage>(c.Substring(0, 2), out var language))
            using (Jetveo.Runtime.Api.Localization.LocalizationContext.Acquire(System.Globalization.CultureInfo.CurrentCulture, language))
                return text();
        using (Jetveo.Runtime.Api.Localization.LocalizationContext.Acquire(System.Globalization.CultureInfo.CurrentCulture,
                   Jetveo.Runtime.Api.Localization.FrameworkLanguage.en))
            return text();
    }

    public static string In(Tenant tenant, Func<string> pattern, params object[] args) => Format(In(tenant, pattern), args);

    public static IDisposable For(Tenant tenant)
    {
        var language = LanguageOf(tenant);
        return language == null
            ? NoScope.Instance
            : Jetveo.Runtime.Api.Localization.LocalizationContext.Acquire(System.Globalization.CultureInfo.CurrentCulture, language.Value);
    }

    public static IReadOnlyList<string> All(Func<string> text)
    {
        var result = new List<string>();
        foreach (Jetveo.Runtime.Api.Localization.FrameworkLanguage language in Enum.GetValues(typeof(Jetveo.Runtime.Api.Localization.FrameworkLanguage)))
        {
            string value;
            using (Jetveo.Runtime.Api.Localization.LocalizationContext.Acquire(System.Globalization.CultureInfo.CurrentCulture, language))
                value = text();
            if (!string.IsNullOrEmpty(value) && !result.Contains(value))
                result.Add(value);
        }
        return result;
    }

    public static bool StartsWithAny(string text, Func<string> marker)
    {
        foreach (var m in All(marker))
            if ((text ?? "").StartsWith(m, StringComparison.Ordinal))
                return true;
        return false;
    }

    public static bool ContainsAny(string text, Func<string> marker)
    {
        foreach (var m in All(marker))
            if ((text ?? "").Contains(m, StringComparison.Ordinal))
                return true;
        return false;
    }

    public static string ReplacePrefix(string text, Func<string> from, Func<string> to)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        foreach (Jetveo.Runtime.Api.Localization.FrameworkLanguage language in Enum.GetValues(typeof(Jetveo.Runtime.Api.Localization.FrameworkLanguage)))
        {
            string prefix, replacement;
            using (Jetveo.Runtime.Api.Localization.LocalizationContext.Acquire(System.Globalization.CultureInfo.CurrentCulture, language))
            {
                prefix = from();
                replacement = to();
            }
            if (!string.IsNullOrEmpty(prefix) && text.StartsWith(prefix, StringComparison.Ordinal))
                return replacement + text.Substring(prefix.Length);
        }
        return null;
    }

    public static bool EqualsAny(string text, Func<string> message)
    {
        foreach (var m in All(message))
            if (string.Equals(text ?? "", m, StringComparison.Ordinal))
                return true;
        return false;
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new NoScope();
        public void Dispose() { }
    }
}
