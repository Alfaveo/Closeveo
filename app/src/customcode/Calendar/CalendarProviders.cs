namespace Closeveo;

using System;
using System.Linq;
using System.Net;

public static class CalendarProviders
{
    private static readonly OutlookCalendarProvider _outlook = new OutlookCalendarProvider();
    private static readonly GoogleCalendarProvider _google = new GoogleCalendarProvider();

    public static ICalendarProvider For(Activity a)
    {
        if (a == null) return null;
        if (string.IsNullOrWhiteSpace(a.MeetingExternalEventId))
            return CalendarConnection.ProviderFor(ActivityUtils.SafeAssignedTo(a));

        var p = a.MeetingProvider;
        if (p == ActivityMeetingProvider.Google || p == ActivityMeetingProvider.Microsoft)
            return For(p);
        return CalendarConnection.ProviderFor(ActivityUtils.SafeAssignedTo(a)) ?? For(ActivityMeetingProvider.Microsoft);
    }

    internal static Func<ActivityMeetingProvider, ICalendarProvider> ProviderOverride = null;

    public static ICalendarProvider For(ActivityMeetingProvider p)
    {
        if (ProviderOverride != null) return ProviderOverride(p);
        if (p == ActivityMeetingProvider.Google) return _google.IsEnabled ? _google : null;
        if (p == ActivityMeetingProvider.None) return null;
        return _outlook.IsEnabled ? _outlook : null;
    }
}

public static class CalendarConnection
{

    public static ActivityMeetingProvider ProviderOf(AppUser user)
    {
        if (user == null) return null;
        if (MicrosoftOAuthService.IsConnected(user)) return ActivityMeetingProvider.Microsoft;
        if (GoogleOAuthService.IsConnected(user)) return ActivityMeetingProvider.Google;
        return null;
    }

    public static ICalendarProvider ProviderFor(AppUser user)
    {
        var p = ProviderOf(user);
        return p == null ? null : CalendarProviders.For(p);
    }

    public static bool IsConnected(AppUser user) => ProviderOf(user) != null;

    public static bool IsConnected(AppUser user, ActivityMeetingProvider provider) =>
        provider == ActivityMeetingProvider.Google ? GoogleOAuthService.IsConnected(user) : MicrosoftOAuthService.IsConnected(user);

    public static string Name(ActivityMeetingProvider provider) =>
        provider == ActivityMeetingProvider.Google ? "Google" : "Microsoft 365";

    public static string WhyNotConnected(AppUser user)
    {
        if (user == null) return App.Translations.Calendar.NoActivityOwner;
        if (IsConnected(user)) return null;

        if (MicrosoftOAuthService.WasLost(user)) return MicrosoftOAuthService.WhyNotConnected(user);
        if (GoogleOAuthService.WasLost(user)) return GoogleOAuthService.WhyNotConnected(user);
        return Texts.Format(App.Translations.Calendar.NoCalendarConnected, user.Name);
    }

    public static string WhyNotConnected(AppUser user, ActivityMeetingProvider provider)
    {
        if (user == null) return App.Translations.Calendar.NoActivityOwner;
        if (IsConnected(user, provider)) return null;
        var now = ProviderOf(user);
        if (now != null)
            return Texts.Format(App.Translations.Calendar.ConnectedToOther, Name(provider), user.Name, Name(now));
        return provider == ActivityMeetingProvider.Google ? GoogleOAuthService.WhyNotConnected(user) : MicrosoftOAuthService.WhyNotConnected(user);
    }

    public static string Describe(AppUser user)
    {
        if (user == null) return "";
        var p = ProviderOf(user);
        if (p != null) return Texts.Format(App.Translations.Calendar.ConnectedAsVia, CalendarEmail(user, p), Name(p));
        return MicrosoftOAuthService.WasLost(user) || GoogleOAuthService.WasLost(user)
            ? Texts.Format(App.Translations.Calendar.NotConnectedBecause, WhyNotConnected(user))
            : App.Translations.Calendar.NotConnected;
    }

    public static string CalendarEmail(AppUser user)
    {
        var p = ProviderOf(user);
        return p == null ? null : CalendarEmail(user, p);
    }

    public static string CalendarEmail(AppUser user, ActivityMeetingProvider provider)
    {
        if (user == null) return null;
        var email = provider == ActivityMeetingProvider.Google ? user.GoogleEmail : user.MicrosoftEmail;
        return string.IsNullOrWhiteSpace(email) ? null : email.Trim();
    }

    internal static Func<ActivityMeetingProvider, bool> OutboundEnabledOverride = null;

    public static bool OutboundEnabled(ActivityMeetingProvider provider) =>
        OutboundEnabledOverride != null ? OutboundEnabledOverride(provider)
        : provider == ActivityMeetingProvider.Google
            ? TenantConfig.AmbientGoogle().CalendarOutboundEnabled
            : TenantConfig.AmbientMicrosoft().CalendarOutboundEnabled;

    public static string OutboundSwitchName(ActivityMeetingProvider provider) =>
        provider == ActivityMeetingProvider.Google ? "Settings › Modules › Google Workspace: calendar outbound" : "Settings › Modules › Microsoft 365: calendar outbound";

    public static bool AnyProviderEnabled() => TenantConfig.AmbientMicrosoft().Enabled || TenantConfig.AmbientGoogle().Enabled;

    public static string ReadCursor(AppUser user, ActivityMeetingProvider provider) =>
        provider == ActivityMeetingProvider.Google ? user.GoogleCalendarSyncToken : user.MicrosoftCalendarDeltaLink;

    public static void WriteCursor(AppUser user, ActivityMeetingProvider provider, string value)
    {
        if (provider == ActivityMeetingProvider.Google) user.GoogleCalendarSyncToken = value ?? "";
        else user.MicrosoftCalendarDeltaLink = value ?? "";
    }

    public static string StatusLine(AppDatabase db, IBusinessContext ctx)
        => AnyProviderEnabled() ? Describe(UserUtils.CurrentAppUser(db, ctx?.User)) : App.Translations.Calendar.SwitchedOffOnInstance;

    public static string StatusHtml(AppDatabase db, IBusinessContext ctx, bool withStatus = true)
    {
        var me = UserUtils.CurrentAppUser(db, ctx?.User);
        string Enc(string s) => WebUtility.HtmlEncode(s ?? "");

        var lines = new System.Collections.Generic.List<string>();
        var label = $"<b>{Enc(App.Translations.Calendar.ErrorPrefix)}</b> ";
        if (withStatus)
            lines.Add(label + Enc(StatusLine(db, ctx)));

        lines.Add(TenantConfig.AmbientMicrosoft().CalendarAutoPush
            ? App.Translations.Calendar.AutoSendOnHtml
            : App.Translations.Calendar.AutoSendOffHtml);

        var link = UserUtils.MyProfileLinkHtml(db, ctx);
        if (!string.IsNullOrEmpty(link))
            lines.Add(link);

        return string.Concat(lines.Select(l => $"<p style=\"margin:0 0 6px 0\">{l}</p>"));
    }
}
