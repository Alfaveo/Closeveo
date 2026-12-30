namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

public static class ZoomMeetingService
{
    public const string DefaultBaseUrl = "https://api.zoom.us/v2";

    internal static string BaseUrlOverride = null;
    internal static Func<HttpRequestMessage, Task<HttpResponseMessage>> SendOverride = null;

    public static string BaseUrl => (BaseUrlOverride ?? DefaultBaseUrl).TrimEnd('/');

    private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    public sealed class ZoomResult
    {
        public bool Success;
        public bool NotFound;
        public string MeetingId;
        public string JoinUrl;
        public string Error;

        public static ZoomResult Fail(string error, bool notFound = false) => new ZoomResult { Success = false, Error = error, NotFound = notFound };
    }

    public static ZoomResult Create(AppDatabase db, AppUser owner, string topic, DateTime start, DateTime end)
    {
        var token = ZoomOAuthService.GetValidAccessToken(db, owner);
        if (token == null)
            return ZoomResult.Fail(ZoomOAuthService.WhyNotConnected(owner) ?? App.Translations.Integrations.ZoomAccessToken);

        var (status, body, error) = Send(HttpMethod.Post, "/users/me/meetings", token, MeetingJson(topic, start, end, forCreate: true));
        if (error != null) return ZoomResult.Fail(error);
        if (status != HttpStatusCode.Created && status != HttpStatusCode.OK)
            return ZoomResult.Fail(Texts.Format(App.Translations.Integrations.ZoomAnswered, (int)status, ErrorOf(body)));

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString()) : null;
            var join = root.TryGetProperty("join_url", out var joinEl) && joinEl.ValueKind == JsonValueKind.String ? joinEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(join))
                return ZoomResult.Fail(App.Translations.Integrations.ZoomCreatedMeetingButReturned);
            return new ZoomResult { Success = true, MeetingId = id, JoinUrl = join };
        }
        catch (JsonException ex)
        {
            return ZoomResult.Fail(Texts.Format(App.Translations.Integrations.ZoomAnsweredUnreadableJson, ex.Message));
        }
    }

    public static ZoomResult Update(AppDatabase db, AppUser owner, string meetingId, string topic, DateTime start, DateTime end)
    {
        if (string.IsNullOrWhiteSpace(meetingId)) return ZoomResult.Fail(App.Translations.Integrations.ZoomMeetingId, notFound: true);
        var token = ZoomOAuthService.GetValidAccessToken(db, owner);
        if (token == null)
            return ZoomResult.Fail(ZoomOAuthService.WhyNotConnected(owner) ?? App.Translations.Integrations.ZoomAccessToken);

        var (status, body, error) = Send(new HttpMethod("PATCH"), $"/meetings/{Uri.EscapeDataString(meetingId)}", token, MeetingJson(topic, start, end, forCreate: false));
        if (error != null) return ZoomResult.Fail(error);
        if (status == HttpStatusCode.NotFound) return ZoomResult.Fail(App.Translations.Integrations.ZoomMeetingLongerExists, notFound: true);
        if (status != HttpStatusCode.NoContent && status != HttpStatusCode.OK)
            return ZoomResult.Fail(Texts.Format(App.Translations.Integrations.ZoomAnswered, (int)status, ErrorOf(body)));
        return new ZoomResult { Success = true, MeetingId = meetingId };
    }

    public static ZoomResult Delete(AppDatabase db, AppUser owner, string meetingId)
    {
        if (string.IsNullOrWhiteSpace(meetingId)) return new ZoomResult { Success = true };
        var token = ZoomOAuthService.GetValidAccessToken(db, owner);
        if (token == null)
            return ZoomResult.Fail(ZoomOAuthService.WhyNotConnected(owner) ?? App.Translations.Integrations.ZoomAccessToken);

        var (status, body, error) = Send(HttpMethod.Delete, $"/meetings/{Uri.EscapeDataString(meetingId)}", token, null);
        if (error != null) return ZoomResult.Fail(error);
        if (status == HttpStatusCode.NotFound) return new ZoomResult { Success = true, NotFound = true, MeetingId = meetingId };
        if (status != HttpStatusCode.NoContent && status != HttpStatusCode.OK)
            return ZoomResult.Fail(Texts.Format(App.Translations.Integrations.ZoomAnswered, (int)status, ErrorOf(body)));
        return new ZoomResult { Success = true, MeetingId = meetingId };
    }

    public static string ReadAccountEmail(string accessToken, out string error)
    {
        var (status, body, sendError) = Send(HttpMethod.Get, "/users/me", accessToken, null);
        error = sendError;
        if (sendError != null) return null;
        if (status != HttpStatusCode.OK) { error = Texts.Format(App.Translations.Integrations.ZoomAnswered, (int)status, ErrorOf(body)); return null; }
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("email", out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    internal static Dictionary<string, object> MeetingJson(string topic, DateTime start, DateTime end, bool forCreate)
    {
        var minutes = Math.Max(1, (int)Math.Round((end - start).TotalMinutes));
        var json = new Dictionary<string, object>
        {
            ["topic"] = string.IsNullOrWhiteSpace(topic) ? "Meeting" : (topic.Length > 200 ? topic.Substring(0, 200) : topic),
            ["type"] = 2,
            ["start_time"] = start.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            ["timezone"] = GoogleCalendarService.TimeZoneIdFor(BusinessTimeZone.Current),
            ["duration"] = minutes,
        };
        if (forCreate)
            json["settings"] = new Dictionary<string, object> { ["join_before_host"] = true, ["waiting_room"] = false };
        return json;
    }

    private static (HttpStatusCode Status, string Body, string Error) Send(HttpMethod method, string path, string token, object json)
    {
        try
        {
            using var request = new HttpRequestMessage(method, BaseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (json != null)
                request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
            using var response = SendOverride != null
                ? SendOverride(request).GetAwaiter().GetResult()
                : _http.SendAsync(request).GetAwaiter().GetResult();
            var body = response.Content == null ? "" : response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return (response.StatusCode, body, null);
        }
        catch (Exception ex)
        {
            return (0, "", $"Zoom did not answer: {ex.Message}");
        }
    }

    private static string ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString();
        }
        catch (JsonException)
        {
        }
        return string.IsNullOrWhiteSpace(body) ? "(no body)" : (body.Length > 200 ? body.Substring(0, 200) : body);
    }
}
