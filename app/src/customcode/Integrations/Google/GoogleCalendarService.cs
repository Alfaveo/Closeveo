namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public static class GoogleCalendarService
{
    public const string DefaultBaseUrl = "https://www.googleapis.com/calendar/v3";
    public const string CalendarId = "primary";

    internal static string BaseUrlOverride = null;
    internal static Func<HttpRequestMessage, Task<HttpResponseMessage>> SendOverride = null;
    internal static Action<string> LogInfo = m => App.Log.Info(m);
    internal static Action<string> LogWarning = m => App.Log.Warning(m);

    public static string BaseUrl => (BaseUrlOverride ?? DefaultBaseUrl).TrimEnd('/');
    private static string EventsUrl => $"{BaseUrl}/calendars/{CalendarId}/events";

    private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    public static string TimeZoneIdFor(TimeZoneInfo zone)
    {
        var id = zone?.Id ?? "UTC";
        if (!id.Contains('/') && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
            return iana;
        return id;
    }

    public sealed class GoogleOperationResult
    {
        public bool Success;
        public int? StatusCode;
        public GoogleEventInfo Event;
        public string ErrorCode;
        public string ErrorMessage;
        public bool NotFound;
        public bool Unauthorized => StatusCode == 401;
        public bool Throttled;

        public string Message => Success ? "SUCCESS" : $"{ErrorCode}: {ErrorMessage}";
    }

    public sealed class GoogleEventInfo
    {
        public string Id;
        public string ICalUId;
        public string Subject;
        public string Description;
        public string HtmlLink;
        public string HangoutLink;
        public string ConferenceId;
        public string Status;
        public DateTime? Start;
        public DateTime? End;
        public bool IsAllDay;
        public string OrganizerEmail;
        public string OrganizerName;
        public string[] AttendeeEmails = Array.Empty<string>();
        public string[] AttendeeNames = Array.Empty<string>();
        public string[] AttendeeResponses = Array.Empty<string>();
        public string ETag;
        public string Transparency;
        public string SelfResponse;

        public bool IsCancelled => string.Equals(Status, "cancelled", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class GoogleEventLookup
    {
        public GoogleEventInfo Event;
        public bool NotFound;
        public bool Unauthorized;
        public string ErrorCode;
        public string ErrorMessage;
        public bool Failed => Event == null && !NotFound;
    }

    public sealed class GoogleChanges
    {
        public List<GoogleEventInfo> Events = new List<GoogleEventInfo>();
        public string SyncToken;
        public bool FullResyncRequired;
        public bool Unauthorized;
        public string Error;
    }

    internal static Dictionary<string, object> BuildEventJson(
        string subject, DateTime start, DateTime end, bool isAllDay,
        List<(string Email, string Name)> attendees, string description, string locationText,
        bool withConference, TimeZoneInfo zone, string conferenceRequestId = null,
        bool isPrivate = false, int? reminderMinutesBeforeStart = null)
    {
        var tz = TimeZoneIdFor(zone);
        object Point(DateTime value) => new Dictionary<string, object>
        {
            ["dateTime"] = value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            ["timeZone"] = tz,
        };

        var json = new Dictionary<string, object>
        {
            ["summary"] = subject ?? "",
            ["transparency"] = "opaque",

            ["extendedProperties"] = new Dictionary<string, object>
            {
                ["private"] = new Dictionary<string, object> { ["crm"] = "1" },
            },
        };

        if (isAllDay)
        {

            var first = start.Date;
            var last = end.Date > first ? end.Date : first.AddDays(1);
            json["start"] = new Dictionary<string, object> { ["date"] = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            json["end"] = new Dictionary<string, object> { ["date"] = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
        else
        {
            json["start"] = Point(start);
            json["end"] = Point(end > start ? end : start.AddMinutes(30));
        }

        if (!string.IsNullOrWhiteSpace(description))
            json["description"] = description;
        if (!string.IsNullOrWhiteSpace(locationText))
            json["location"] = locationText;

        json["attendees"] = (attendees ?? new List<(string Email, string Name)>())
            .Where(a => !string.IsNullOrWhiteSpace(a.Email))
            .Select(a =>
            {
                var attendee = new Dictionary<string, object> { ["email"] = a.Email.Trim() };
                if (!string.IsNullOrWhiteSpace(a.Name)) attendee["displayName"] = a.Name.Trim();
                return attendee;
            })
            .ToArray();

        if (isPrivate)
            json["visibility"] = "private";
        if (reminderMinutesBeforeStart.HasValue)
        {
            json["reminders"] = new Dictionary<string, object>
            {
                ["useDefault"] = false,
                ["overrides"] = new[] { new Dictionary<string, object> { ["method"] = "popup", ["minutes"] = reminderMinutesBeforeStart.Value } },
            };
        }

        if (withConference)
        {
            json["conferenceData"] = new Dictionary<string, object>
            {
                ["createRequest"] = new Dictionary<string, object>
                {
                    ["requestId"] = conferenceRequestId ?? Guid.NewGuid().ToString("N"),
                    ["conferenceSolutionKey"] = new Dictionary<string, object> { ["type"] = "hangoutsMeet" },
                },
            };
        }

        return json;
    }

    internal static GoogleEventInfo ParseEvent(JsonElement e, TimeZoneInfo zone)
    {
        string Str(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var info = new GoogleEventInfo
        {
            Id = Str(e, "id"),
            ICalUId = Str(e, "iCalUID"),
            Subject = Str(e, "summary"),
            Description = Str(e, "description"),
            HtmlLink = Str(e, "htmlLink"),
            HangoutLink = Str(e, "hangoutLink"),
            Status = Str(e, "status"),
            ETag = Str(e, "etag"),
            Transparency = Str(e, "transparency"),
        };

        if (e.TryGetProperty("start", out var start))
        {
            var date = Str(start, "date");
            info.IsAllDay = date != null;
            info.Start = date != null ? ParseDate(date) : ParseDateTime(Str(start, "dateTime"), zone);
        }
        if (e.TryGetProperty("end", out var end))
        {
            var date = Str(end, "date");
            info.End = date != null ? ParseDate(date) : ParseDateTime(Str(end, "dateTime"), zone);
        }

        if (e.TryGetProperty("conferenceData", out var conference) && conference.ValueKind == JsonValueKind.Object)
        {
            info.ConferenceId = Str(conference, "conferenceId");
            if (string.IsNullOrWhiteSpace(info.HangoutLink) && conference.TryGetProperty("entryPoints", out var entryPoints)
                && entryPoints.ValueKind == JsonValueKind.Array)
            {
                info.HangoutLink = entryPoints.EnumerateArray()
                    .Where(p => Str(p, "entryPointType") == "video")
                    .Select(p => Str(p, "uri"))
                    .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
            }
        }

        if (e.TryGetProperty("organizer", out var organizer))
        {
            info.OrganizerEmail = Str(organizer, "email");
            info.OrganizerName = Str(organizer, "displayName");
        }

        if (e.TryGetProperty("attendees", out var attendees) && attendees.ValueKind == JsonValueKind.Array)
        {
            var emails = new List<string>();
            var names = new List<string>();
            var responses = new List<string>();
            foreach (var a in attendees.EnumerateArray())
            {
                var email = Str(a, "email");
                if (string.IsNullOrWhiteSpace(email)) continue;

                emails.Add(email);
                names.Add(Str(a, "displayName") ?? "");
                responses.Add(MapResponse(Str(a, "responseStatus")));
                if (a.TryGetProperty("self", out var self) && self.ValueKind == JsonValueKind.True)
                    info.SelfResponse = MapResponse(Str(a, "responseStatus"));
            }
            info.AttendeeEmails = emails.ToArray();
            info.AttendeeNames = names.ToArray();
            info.AttendeeResponses = responses.ToArray();
        }

        return info;
    }

    internal static string MapResponse(string googleStatus)
    {
        switch (googleStatus)
        {
            case "accepted": return "accepted";
            case "declined": return "declined";
            case "tentative": return "tentativelyAccepted";
            case "needsAction": return "none";
            default: return "";
        }
    }

    private static DateTime? ParseDate(string value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null;

    internal static DateTime? ParseDateTime(string value, TimeZoneInfo zone)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return null;
        var local = TimeZoneInfo.ConvertTime(dto, zone ?? TimeZoneInfo.Utc);
        return DateTime.SpecifyKind(local.DateTime, DateTimeKind.Unspecified);
    }

    internal static string ToUtcRfc3339(DateTime wallClock, TimeZoneInfo zone)
    {
        var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified), zone ?? TimeZoneInfo.Utc);
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    internal static GoogleOperationResult ParseError(int status, string body)
    {
        string code = null, message = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                if (error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                    code = errors.EnumerateArray().Select(x => x.TryGetProperty("reason", out var r) ? r.GetString() : null).FirstOrDefault(r => r != null);
                if (code == null && error.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String)
                    code = s.GetString();
            }
        }
        catch {   }

        code ??= $"HTTP{status}";
        var throttled = status == 429
            || (status == 403 && (code == "rateLimitExceeded" || code == "userRateLimitExceeded" || code == "quotaExceeded"));
        return new GoogleOperationResult
        {
            Success = false,
            StatusCode = status,
            ErrorCode = code,
            ErrorMessage = message ?? $"HTTP {status}",

            NotFound = status == 404 || status == 410,
            Throttled = throttled,
        };
    }

    private static async Task<(int Status, string Body)> SendAsync(HttpMethod method, string url, string accessToken,
        object content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (content != null)
            request.Content = new StringContent(JsonSerializer.Serialize(content), Encoding.UTF8, "application/json");

        using var response = SendOverride != null
            ? await SendOverride(request)
            : await _httpClient.SendAsync(request, ct);
        var body = response.Content == null ? "" : await response.Content.ReadAsStringAsync();

        LogInfo($"Google {method} {PathOnly(url)} -> {(int)response.StatusCode}");
        return ((int)response.StatusCode, body);
    }

    private static string PathOnly(string url)
    {
        var withoutQuery = (url ?? "").Split('?')[0];
        return withoutQuery.StartsWith(BaseUrl, StringComparison.OrdinalIgnoreCase) ? withoutQuery.Substring(BaseUrl.Length) : withoutQuery;
    }

    private static async Task<GoogleOperationResult> WriteAsync(HttpMethod method, string url, string accessToken, object content,
        TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var (status, body) = await SendAsync(method, url, accessToken, content, ct);
            if (status >= 200 && status < 300)
            {
                GoogleEventInfo info = null;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    info = ParseEvent(doc.RootElement, zone);
                }
                return new GoogleOperationResult { Success = true, StatusCode = status, Event = info };
            }

            var error = ParseError(status, body);
            if (!error.NotFound)
                LogWarning($"Google {method} {PathOnly(url)} failed: {error.Message}");
            return error;
        }
        catch (Exception ex)
        {
            LogWarning($"Google {method} {PathOnly(url)} failed: {ex.Message}");
            return new GoogleOperationResult { Success = false, ErrorCode = "TransportError", ErrorMessage = ex.Message };
        }
    }

    private static string EventUrl(string eventId) => $"{EventsUrl}/{Uri.EscapeDataString(eventId ?? "")}";

    public static Task<GoogleOperationResult> InsertEventAsync(string accessToken, string subject, DateTime start, DateTime end, bool isAllDay,
        List<(string Email, string Name)> attendees, string description, bool createMeet, string locationText,
        TimeZoneInfo zone = null, CancellationToken ct = default, bool isPrivate = false, int? reminderMinutesBeforeStart = null)
    {
        zone ??= BusinessTimeZone.Current;
        var json = BuildEventJson(subject, start, end, isAllDay, attendees, description, locationText, createMeet, zone,
            isPrivate: isPrivate, reminderMinutesBeforeStart: reminderMinutesBeforeStart);
        var url = $"{EventsUrl}?sendUpdates={SendUpdates(attendees)}{(createMeet ? "&conferenceDataVersion=1" : "")}";
        return WriteAsync(HttpMethod.Post, url, accessToken, json, zone, ct);
    }

    public static Task<GoogleOperationResult> PatchEventAsync(string accessToken, string eventId, string subject, DateTime start, DateTime end,
        bool isAllDay, List<(string Email, string Name)> attendees, string description, string locationText,
        TimeZoneInfo zone = null, CancellationToken ct = default, bool isPrivate = false, int? reminderMinutesBeforeStart = null)
    {
        zone ??= BusinessTimeZone.Current;
        var json = BuildEventJson(subject, start, end, isAllDay, attendees, description, locationText, false, zone,
            isPrivate: isPrivate, reminderMinutesBeforeStart: reminderMinutesBeforeStart);

        var url = $"{EventUrl(eventId)}?sendUpdates={SendUpdates(attendees)}&conferenceDataVersion=1";
        return WriteAsync(new HttpMethod("PATCH"), url, accessToken, json, zone, ct);
    }

    internal static string SendUpdates(List<(string Email, string Name)> attendees) =>
        attendees != null && attendees.Any(a => !string.IsNullOrWhiteSpace(a.Email)) ? "all" : "none";

    public static Task<GoogleOperationResult> DeleteEventAsync(string accessToken, string eventId, bool notifyAttendees,
        CancellationToken ct = default)
    {
        var url = $"{EventUrl(eventId)}?sendUpdates={(notifyAttendees ? "all" : "none")}";
        return WriteAsync(HttpMethod.Delete, url, accessToken, null, BusinessTimeZone.Current, ct);
    }

    public static async Task<GoogleEventLookup> GetEventAsync(string accessToken, string eventId, TimeZoneInfo zone = null,
        CancellationToken ct = default)
    {
        zone ??= BusinessTimeZone.Current;
        var url = EventUrl(eventId);
        try
        {
            var (status, body) = await SendAsync(HttpMethod.Get, url, accessToken, null, ct);
            if (status >= 200 && status < 300)
            {
                using var doc = JsonDocument.Parse(body);
                return new GoogleEventLookup { Event = ParseEvent(doc.RootElement, zone) };
            }

            var error = ParseError(status, body);
            if (error.NotFound) return new GoogleEventLookup { NotFound = true };
            LogWarning($"GoogleCalendarService.GetEventAsync({eventId}) failed: {error.Message}");
            return new GoogleEventLookup { Unauthorized = error.Unauthorized, ErrorCode = error.ErrorCode, ErrorMessage = error.ErrorMessage };
        }
        catch (Exception ex)
        {

            LogWarning($"GoogleCalendarService.GetEventAsync({eventId}) failed: {ex.Message}");
            return new GoogleEventLookup { ErrorCode = "TransportError", ErrorMessage = ex.Message };
        }
    }

    public static async Task<(List<CalendarBusyEvent> Events, string Error, bool Unauthorized)> ListWindowAsync(
        string accessToken, DateTime from, DateTime to, TimeZoneInfo zone = null, CancellationToken ct = default)
    {
        var pass = await ListChangesAsync(accessToken, null, from, to, zone, ct);
        if (pass.Error != null)
            return (null, pass.Error, pass.Unauthorized);

        var events = pass.Events
            .Where(e => e.Start.HasValue && e.End.HasValue)
            .Select(e => new CalendarBusyEvent
            {
                ExternalEventId = e.Id,
                Subject = e.Subject,
                Start = e.Start.Value,
                End = e.End.Value,
                IsAllDay = e.IsAllDay,
                IsFree = string.Equals(e.Transparency, "transparent", StringComparison.OrdinalIgnoreCase),
                IsCancelled = e.IsCancelled,
                SelfDeclined = e.SelfResponse == "declined",
            })
            .ToList();
        return (events, null, false);
    }

    public static async Task<GoogleChanges> ListChangesAsync(string accessToken, string syncToken, DateTime from, DateTime to,
        TimeZoneInfo zone = null, CancellationToken ct = default)
    {
        zone ??= BusinessTimeZone.Current;
        var result = new GoogleChanges();
        var fullWindow = $"{EventsUrl}?singleEvents=true&showDeleted=true&maxResults=250"
            + $"&timeMin={Uri.EscapeDataString(ToUtcRfc3339(from, zone))}&timeMax={Uri.EscapeDataString(ToUtcRfc3339(to, zone))}";
        var incremental = string.IsNullOrWhiteSpace(syncToken) ? null
            : $"{EventsUrl}?singleEvents=true&showDeleted=true&maxResults=250&syncToken={Uri.EscapeDataString(syncToken)}";

        var baseUrl = incremental ?? fullWindow;
        string pageToken = null;
        while (true)
        {
            var url = pageToken == null ? baseUrl : $"{baseUrl}&pageToken={Uri.EscapeDataString(pageToken)}";
            int status;
            string body;
            try
            {
                (status, body) = await SendAsync(HttpMethod.Get, url, accessToken, null, ct);
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                LogWarning($"GoogleCalendarService.ListChangesAsync failed: {ex.Message}");
                return result;
            }

            if (status < 200 || status >= 300)
            {
                var error = ParseError(status, body);
                if (status == 410 && incremental != null && !result.FullResyncRequired)
                {
                    LogWarning("GoogleCalendarService.ListChangesAsync: the sync token was refused (410), starting over with a full window.");
                    result.FullResyncRequired = true;
                    result.SyncToken = null;
                    result.Events.Clear();
                    baseUrl = fullWindow;
                    pageToken = null;
                    continue;
                }
                result.Unauthorized = error.Unauthorized;
                result.Error = error.Message;
                LogWarning($"GoogleCalendarService.ListChangesAsync failed: {error.Message}");
                return result;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                    result.Events.Add(ParseEvent(item, zone));

            pageToken = root.TryGetProperty("nextPageToken", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (pageToken != null) continue;

            result.SyncToken = root.TryGetProperty("nextSyncToken", out var token) && token.ValueKind == JsonValueKind.String ? token.GetString() : null;
            return result;
        }
    }
}
