namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

public static class VideoConferencing
{
    public enum Kind { None, Teams, Meet, Zoom }

    public static Kind For(AppUser owner, ActivityMeetingProvider calendar)
    {
        var choice = owner?.VideoConference;
        if (choice == null || choice == VideoConference.AUTO)
            return calendar == ActivityMeetingProvider.Microsoft ? Kind.Teams
                : calendar == ActivityMeetingProvider.Google ? Kind.Meet
                : Kind.None;
        if (choice == VideoConference.TEAMS) return calendar == ActivityMeetingProvider.Microsoft ? Kind.Teams : Kind.None;
        if (choice == VideoConference.MEET) return calendar == ActivityMeetingProvider.Google ? Kind.Meet : Kind.None;
        if (choice == VideoConference.ZOOM) return ZoomOAuthService.IsEnabled && ZoomOAuthService.IsConnected(owner) ? Kind.Zoom : Kind.None;
        return Kind.None;
    }

    public static string WhyNone(AppUser owner, ActivityMeetingProvider calendar)
    {
        var choice = owner?.VideoConference;
        if (choice == VideoConference.TEAMS && calendar != ActivityMeetingProvider.Microsoft)
            return App.Translations.Video.TeamsNeedsMicrosoft;
        if (choice == VideoConference.MEET && calendar != ActivityMeetingProvider.Google)
            return App.Translations.Video.MeetNeedsGoogle;
        if (choice == VideoConference.ZOOM && !ZoomOAuthService.IsEnabled)
            return App.Translations.Video.ZoomOff;
        if (choice == VideoConference.ZOOM && !ZoomOAuthService.IsConnected(owner))
            return ZoomOAuthService.WhyNotConnected(owner);
        return null;
    }

    public static Kind Of(Activity activity)
    {
        var c = activity?.MeetingConference;
        return c == VideoConference.TEAMS ? Kind.Teams
            : c == VideoConference.MEET ? Kind.Meet
            : c == VideoConference.ZOOM ? Kind.Zoom
            : Kind.None;
    }

    public static VideoConference EntryOf(Kind kind) => kind switch
    {
        Kind.Teams => VideoConference.TEAMS,
        Kind.Meet => VideoConference.MEET,
        Kind.Zoom => VideoConference.ZOOM,
        _ => VideoConference.NONE,
    };

    public static string Name(Kind kind) => kind switch
    {
        Kind.Teams => "Microsoft Teams",
        Kind.Meet => "Google Meet",
        Kind.Zoom => "Zoom",
        _ => "",
    };

    public static IEnumerable<VideoConference> Options(AppUser user)
    {

        var calendar = CalendarConnection.ProviderOf(user);
        var current = user == null ? null : user.VideoConference;
        var teams = calendar == ActivityMeetingProvider.Microsoft;
        var meet = calendar == ActivityMeetingProvider.Google;
        var zoom = ZoomOAuthService.IsEnabled && ZoomOAuthService.IsConnected(user);
        return VideoConference.AllEntries.ToList().Where(x =>
            x == current
            || x == VideoConference.AUTO
            || x == VideoConference.NONE
            || (x == VideoConference.TEAMS && teams)
            || (x == VideoConference.MEET && meet)
            || (x == VideoConference.ZOOM && zoom));
    }

    public static string StatusText(AppUser user)
    {
        if (user == null) return "";
        var calendar = CalendarConnection.ProviderOf(user);
        var kind = For(user, calendar);
        return kind == Kind.None
            ? App.Translations.Video.NoConference + (WhyNone(user, calendar) is string why ? $" ({why})" : "")
            : Name(kind);
    }

    public static string JoinLabel(Activity activity)
        => JoinLabel(Of(activity), App.Translations.Video.JoinOnline, App.Translations.Video.JoinNamed);

    internal static string JoinLabel(Kind kind, string joinOnline, string joinNamed)
        => kind == Kind.None ? joinOnline : Texts.Format(joinNamed, Name(kind));

    public static (string Html, string Text) InvitationBlock(Kind kind, string joinUrl)
    {
        if (string.IsNullOrWhiteSpace(joinUrl)) return ("", "");
        var name = kind == Kind.None ? App.Translations.Video.OnlineMeeting : Name(kind);
        var html = $"<p><b>{WebUtility.HtmlEncode(name)}:</b> <a href=\"{WebUtility.HtmlEncode(joinUrl)}\">{WebUtility.HtmlEncode(joinUrl)}</a></p>";
        var text = $"{name}: {joinUrl}";
        return (html, text);
    }
}
