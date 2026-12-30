namespace Closeveo;

using System;
using System.Linq;

public static class BookingSettings
{
    public const string ModuleCode = "BOOKING";
    private const int MaxSlugLength = 60;

    public static bool IsOn(AppDatabase db, IBusinessContext ctx) => ModuleCatalog.IsOn(db, ctx, ModuleCode);

    public static bool SlugFormat(string slug)
    {
        if (string.IsNullOrEmpty(slug) || slug.Length > MaxSlugLength) return false;
        var dash = true;
        foreach (var c in slug)
        {
            if (c == '-')
            {
                if (dash) return false;
                dash = true;
                continue;
            }
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;
            dash = false;
        }
        return !dash;
    }

    public static bool OwnerSlugFormat(string slug) => string.IsNullOrEmpty(slug) || SlugFormat(slug);

    public static bool OwnerSlugFree(AppDatabase db, AppUser user)
    {
        var slug = user?.BookingSlug;
        if (user == null || string.IsNullOrEmpty(slug)) return true;
        var id = user.Id;
        return !db.AppUserSet.Any(u => u.BookingSlug == slug && u.Id != id) && !db.ProductSet.Any(p => p.BookingSlug == slug);
    }

    public static bool OwnerSlugFree(AppDatabase db, Product product)
    {
        var slug = product?.BookingSlug;
        if (product == null || string.IsNullOrEmpty(slug)) return true;
        var id = product.Id;
        return !db.ProductSet.Any(p => p.BookingSlug == slug && p.Id != id) && !db.AppUserSet.Any(u => u.BookingSlug == slug);
    }

    public static bool TypeSlugFree(AppDatabase db, IBusinessContext ctx, MeetingType type)
    {
        var slug = (type?.Slug ?? "").Trim().ToLowerInvariant();
        if (type == null || string.IsNullOrEmpty(slug)) return true;
        var id = type.Id;
        return !db.MeetingTypeSet.Any(t => t.Slug == slug && t.Id != id);
    }

    public static bool OneHost(MeetingType type) => type != null && (type.User != null) != (type.Product != null);

    public static string HostName(MeetingType type) => type?.User?.Name ?? type?.Product?.Name ?? "";

    public static string TypeSubtitle(MeetingType type) =>
        type == null ? "" : (HostName(type) + " · " + type.DurationMinutes + " min").Trim(' ', '·');

    public static bool LanguageOk(string language) =>
        string.IsNullOrEmpty(language) || language == "en";

    public static string PublicUrl(string slug) =>
        string.IsNullOrWhiteSpace(slug) ? "" : OAuthState.InstanceBaseUrl() + "/public/calendar?Slug=" + Uri.EscapeDataString(slug.Trim());

    public static string PublicLine(string slug) =>
        OwnerSlugFormat(slug) && !string.IsNullOrEmpty(slug)
            ? Texts.Format(App.Translations.Booking.PublicPageAt, PublicUrl(slug))
            : App.Translations.Booking.PublicPageNone;

    public static string TypePublicUrl(string typeSlug)
    {
        var t = (typeSlug ?? "").Trim();
        if (!SlugFormat(t)) return "";
        return OAuthState.InstanceBaseUrl() + "/public/calendar?meeting=" + Uri.EscapeDataString(t);
    }

    public static string TypePublicUrl(string hostSlug, string typeSlug) => TypePublicUrl(typeSlug);

    public static string TypePublicUrl(MeetingType type) =>
        type == null || !OneHost(type) ? "" : TypePublicUrl(type.Slug);

    public static string TypePublicLine(MeetingType type)
    {
        var url = TypePublicUrl(type?.Slug);
        if (url.Length > 0)
            return Texts.Format(App.Translations.Booking.PublicPageAt, url);
        return App.Translations.Booking.PublicPageNone;
    }

    public static IQueryable<MeetingType> TypesOf(AppDatabase db, IBusinessContext ctx, AppUser user)
    {
        if (user == null || !Scope.CanViewUser(db, ctx, user)) return db.MeetingTypeSet.Where(t => false);
        return Scope.Owned(db.MeetingTypeSet, db, ctx).Where(t => t.User == user);
    }

    public static IQueryable<MeetingType> TypesOf(AppDatabase db, IBusinessContext ctx, Product product)
    {
        if (product == null || !Scope.CanView(db, ctx, product)) return db.MeetingTypeSet.Where(t => false);
        return Scope.Owned(db.MeetingTypeSet, db, ctx).Where(t => t.Product == product);
    }

    public static bool CanCreateType(AppDatabase db, IBusinessContext ctx, MeetingType type) =>
        type != null && IsOn(db, ctx) && Access.MayWrite(ctx, db)
        && (Access.CanManageConfig(ctx, db)
            || (type.User != null && type.Product == null && ctx?.User != null && type.User.Account != null && type.User.Account.Id == ctx.User.Id))
        && Scope.CanUse(db, ctx, type.User, type.Product, type.InquirySource);

    public static bool CanOpenType(AppDatabase db, IBusinessContext ctx, MeetingType type) =>
        type != null && IsOn(db, ctx) && Scope.CanView(db, ctx, type)
        && (Access.CanManageConfig(ctx, db)
            || (type.User != null && ctx?.User != null && type.User.Account != null && type.User.Account.Id == ctx.User.Id));

    public static bool ZoneKnown(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return true;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()) != null; }
        catch (Exception) { return false; }
    }

    public static bool TimeOk(string text) => SlotFinder.ParseMinutes(text) >= 0;

    public static bool RuleOrder(AvailabilityRule rule)
    {
        if (rule == null) return true;
        var from = SlotFinder.ParseMinutes(rule.From);
        var to = SlotFinder.ParseMinutes(rule.To);
        return from < 0 || to < 0 || to > from;
    }

    public static IQueryable<AvailabilityRule> RulesOf(AppDatabase db, IBusinessContext ctx, AppUser user)
    {
        if (user == null || !Scope.CanViewUser(db, ctx, user)) return db.AvailabilityRuleSet.Where(r => false);
        return db.AvailabilityRuleSet.Where(r => r.User == user);
    }

    public static bool CanOpenRule(AppDatabase db, IBusinessContext ctx, AvailabilityRule rule) =>
        rule?.User != null && ctx?.User != null
        && (Access.CanManageConfig(ctx, db) || (rule.User.Account != null && rule.User.Account.Id == ctx.User.Id))
        && Scope.CanViewUser(db, ctx, rule.User) && IsOn(db, ctx);

    public static bool ReturnUrlsOk(string lines)
    {
        foreach (var raw in (lines ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Length <= 8) return false;
            if (!line.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Uri.TryCreate(line, UriKind.Absolute, out _)) return false;
        }
        return true;
    }

    public static IQueryable<Booking> Recent(IQueryable<Booking> bookings)
    {
        var since = DateTime.UtcNow.AddDays(-183);
        return bookings.Where(b => b.StartUtc >= since);
    }

    public static string StartText(AppDatabase db, IBusinessContext ctx, Booking booking)
    {
        if (booking == null) return "";
        var zone = SlotFinder.Zone(TenantContext.Current(db, ctx)?.TimeZone);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(booking.StartUtc, DateTimeKind.Utc), zone);
        return local.ToString("dd.MM.yyyy HH:mm");
    }
}
