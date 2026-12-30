namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public static class OutlookCalendarService
{

    static OutlookCalendarService()
    {
        try
        {
            ThreadPool.GetMinThreads(out var minWorker, out var minIo);
            ThreadPool.SetMinThreads(Math.Max(minWorker, 32), Math.Max(minIo, 32));
        }
        catch {   }
    }

    private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    public static class GraphApi
    {
        public const string DefaultBaseUrl = "https://graph.microsoft.com/v1.0";

        public static string BaseUrl { get; set; } = DefaultBaseUrl;

        public static string DefaultTimeZone => BusinessTimeZone.Current.Id;
    }

    public static class EventTypes
    {
        public const string Free = "free";
        public const string Tentative = "tentative";
        public const string Busy = "busy";
        public const string OutOfOffice = "oof";
        public const string WorkingElsewhere = "workingElsewhere";
        public const string Unknown = "unknown";
    }

    public static class ContentTypes
    {
        public const string Text = "Text";
        public const string Html = "HTML";
    }

    public class OutlookOperationResult
    {
        public bool Success { get; set; }
        public int? StatusCode { get; set; }
        public string EventId { get; set; }
        public string ErrorCode { get; set; }
        public string ErrorMessage { get; set; }
        public string ICalUId { get; set; }
        public string WebLink { get; set; }
        public string JoinUrl { get; set; }
        public string SubscriptionId { get; set; }
        public string ClientState { get; set; }
        public string Resource { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime NewExpiresAt => ExpiresAt;
        public bool NotFound { get; set; }

        public bool Unauthorized => StatusCode == 401;

        public string Message =>
            Success
                ? "SUCCESS"
                : $"{ErrorCode}: {ErrorMessage}";
    }
    public class OutlookEventInfo
    {
        public string Id { get; set; }
        public string Subject { get; set; }
        public string Start { get; set; }
        public string End { get; set; }
        public bool IsAllDay { get; set; }
        public string BodyContent { get; set; }
        public string ICalUId { get; set; }
        public string WebLink { get; set; }
        public string JoinUrl { get; set; }
        public bool IsCancelled { get; set; }
        public bool IsRemoved { get; set; }
        public string ChangeKey { get; set; }
        public string OrganizerEmail { get; set; }
        public string OrganizerName { get; set; }
        public string[] AttendeeEmails { get; set; }
        public string[] AttendeeNames { get; set; }
        public string[] AttendeeResponses { get; set; }
    }

    public class OutlookEventLookup
    {
        public OutlookEventInfo Event { get; set; }
        public bool NotFound { get; set; }
        public bool Unauthorized { get; set; }
        public string ErrorCode { get; set; }
        public string ErrorMessage { get; set; }

        public bool Failed => Event == null && !NotFound;

        public string Message => $"{ErrorCode}: {ErrorMessage}";

        public static OutlookEventLookup FromEvent(OutlookEventInfo info) =>
            new OutlookEventLookup { Event = info };

        public static OutlookEventLookup Missing() =>
            new OutlookEventLookup { NotFound = true };

        public static OutlookEventLookup Error(string errorCode, string errorMessage, bool unauthorized = false) =>
            new OutlookEventLookup { ErrorCode = errorCode, ErrorMessage = errorMessage, Unauthorized = unauthorized };
    }

    private static void LogGraphCall(HttpMethod method, string url, System.Net.HttpStatusCode status)
    {
        App.Log.Info($"Graph {method} {PathOnly(url)} -> {(int)status}");
    }

    private static string PathOnly(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var withoutQuery = url.Split('?')[0];
        return withoutQuery.StartsWith(GraphApi.BaseUrl, StringComparison.OrdinalIgnoreCase)
            ? withoutQuery.Substring(GraphApi.BaseUrl.Length)
            : withoutQuery;
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string url, string accessToken, bool preferTimeZone)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (preferTimeZone)
            request.Headers.Add("Prefer", $"outlook.timezone=\"{GraphApi.DefaultTimeZone}\"");
        return request;
    }

    private static async Task<OutlookOperationResult> ExecuteGraphRequestWithTokenAsync(
        string accessToken,
        HttpMethod method,
        string url,
        object content = null,
        CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(method, url, accessToken, preferTimeZone: false);

        string requestBodyJson = null;
        if (content != null)
        {
            requestBodyJson = JsonSerializer.Serialize(content);
            request.Content = new StringContent(requestBodyJson, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync();
        LogGraphCall(method, url, response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {

            App.Log.Warning($"Graph {method} {PathOnly(url)} failed ({(int)response.StatusCode}), request body {requestBodyJson?.Length ?? 0} B: "
                + ParseErrorResponse(response.StatusCode, body).Message);
        }

        if (response.IsSuccessStatusCode)
        {
            string eventId = null;
            string iCalUId = null;
            string webLink = null;
            string joinUrl = null;
            string subscriptionId = null;
            string clientState = null;
            string resource = null;
            DateTime? expiresAt = null;

            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    var json = JsonSerializer.Deserialize<JsonElement>(body);
                    if (json.TryGetProperty("id", out var idProperty))
                    {

                        eventId = idProperty.GetString();
                        subscriptionId = eventId;
                    }

                    if (json.TryGetProperty("iCalUId", out var iCalUIdProperty))
                        iCalUId = iCalUIdProperty.GetString();

                    if (json.TryGetProperty("webLink", out var webLinkProperty))
                        webLink = webLinkProperty.GetString();

                    if (json.TryGetProperty("onlineMeeting", out var onlineMeetingProp) && onlineMeetingProp.ValueKind == JsonValueKind.Object
                        && onlineMeetingProp.TryGetProperty("joinUrl", out var joinUrlProp))
                    {
                        joinUrl = joinUrlProp.GetString();
                    }

                    if (json.TryGetProperty("clientState", out var clientStateProp))
                        clientState = clientStateProp.GetString();

                    if (json.TryGetProperty("resource", out var resourceProp))
                        resource = resourceProp.GetString();

                    if (json.TryGetProperty("expirationDateTime", out var expirationProp)
                        && DateTime.TryParse(expirationProp.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                            out var expirationParsed))
                    {
                        expiresAt = expirationParsed;
                    }
                }
            }
            catch { }

            return new OutlookOperationResult
            {
                Success = true,
                StatusCode = (int)response.StatusCode,
                EventId = eventId,
                ICalUId = iCalUId,
                WebLink = webLink,
                JoinUrl = joinUrl,
                SubscriptionId = subscriptionId,
                ClientState = clientState,
                Resource = resource,
                ExpiresAt = expiresAt ?? default
            };
        }

        return ParseErrorResponse(response.StatusCode, body);
    }

    internal static Dictionary<string, object> BuildMeetingJson(
        string subject,
        DateTime startDate,
        DateTime endDate,
        List<(string Email, string Name)> attendees,
        string description,
        bool createTeamsMeeting,
        bool isAllDay,
        string locationText,
        string categoryName,
        string timeZone,
        bool includeOnlineMeetingFields,
        bool isPrivate = false,
        int? reminderMinutesBeforeStart = null)
    {

        timeZone = timeZone ?? GraphApi.DefaultTimeZone;

        var eventJson = new Dictionary<string, object>
        {
            ["subject"] = subject,
            ["start"] = new
            {
                dateTime = startDate.ToString("yyyy-MM-ddTHH:mm:ss"),
                timeZone
            },
            ["end"] = new
            {
                dateTime = endDate.ToString("yyyy-MM-ddTHH:mm:ss"),
                timeZone
            },
            ["isAllDay"] = isAllDay,
            ["showAs"] = EventTypes.Busy
        };

        if (!string.IsNullOrWhiteSpace(description))
        {
            eventJson["body"] = new
            {
                contentType = ContentTypes.Html,
                content = description
            };
        }

        if (!string.IsNullOrWhiteSpace(locationText))
        {
            eventJson["location"] = new { displayName = locationText };
        }

        if (!string.IsNullOrWhiteSpace(categoryName))
        {
            eventJson["categories"] = new[] { categoryName };
        }

        if (isPrivate)
        {
            eventJson["sensitivity"] = "private";
            if (attendees == null || attendees.Count == 0)
                eventJson["attendees"] = new object[0];
        }

        if (reminderMinutesBeforeStart.HasValue)
        {
            eventJson["isReminderOn"] = true;
            eventJson["reminderMinutesBeforeStart"] = reminderMinutesBeforeStart.Value;
        }

        if (attendees != null && attendees.Count > 0)
        {
            eventJson["attendees"] = attendees.Select(a => new
            {
                emailAddress = new
                {
                    address = a.Email,
                    name = a.Name
                },
                type = "required"
            }).ToArray();
        }

        if (createTeamsMeeting && includeOnlineMeetingFields)
        {
            eventJson["isOnlineMeeting"] = true;
            eventJson["onlineMeetingProvider"] = "teamsForBusiness";
        }

        return eventJson;
    }

    private const string EventSelectFields =
        "id,iCalUId,subject,start,end,isAllDay,body,webLink,onlineMeeting,attendees,organizer,isCancelled,changeKey,categories";

    private static OutlookEventInfo ParseEventItem(JsonElement eventItem)
    {
        if (eventItem.TryGetProperty("@removed", out _))
        {
            return new OutlookEventInfo
            {
                Id = eventItem.TryGetProperty("id", out var removedId) ? removedId.GetString() : null,
                IsRemoved = true
            };
        }

        string bodyContent = null;
        if (eventItem.TryGetProperty("body", out var bodyProp) && bodyProp.TryGetProperty("content", out var contentProp))
            bodyContent = contentProp.GetString();

        string organizerEmail = null;
        string organizerName = null;
        if (eventItem.TryGetProperty("organizer", out var organizerProp) &&
            organizerProp.TryGetProperty("emailAddress", out var organizerEmailProp) &&
            organizerEmailProp.TryGetProperty("address", out var organizerAddressProp))
        {
            organizerEmail = organizerAddressProp.GetString();
            if (organizerEmailProp.TryGetProperty("name", out var organizerNameProp))
                organizerName = organizerNameProp.GetString();
        }

        var attendeeEmails = new List<string>();
        var attendeeNames = new List<string>();
        var attendeeResponses = new List<string>();
        if (eventItem.TryGetProperty("attendees", out var attendeesProp))
        {
            foreach (var attendee in attendeesProp.EnumerateArray())
            {
                if (attendee.TryGetProperty("emailAddress", out var emailAddressProp) &&
                    emailAddressProp.TryGetProperty("address", out var addressProp))
                {
                    var address = addressProp.GetString();
                    if (!string.IsNullOrWhiteSpace(address))
                    {
                        attendeeEmails.Add(address);
                        attendeeNames.Add(emailAddressProp.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "");

                        attendeeResponses.Add(
                            attendee.TryGetProperty("status", out var statusProp) &&
                            statusProp.TryGetProperty("response", out var responseProp)
                                ? responseProp.GetString() ?? "" : "");
                    }
                }
            }
        }

        string joinUrl = null;
        if (eventItem.TryGetProperty("onlineMeeting", out var onlineMeetingProp) &&
            onlineMeetingProp.ValueKind == JsonValueKind.Object &&
            onlineMeetingProp.TryGetProperty("joinUrl", out var joinUrlProp))
            joinUrl = joinUrlProp.GetString();

        return new OutlookEventInfo
        {
            Id = eventItem.TryGetProperty("id", out var idProp) ? idProp.GetString() : null,
            Subject = eventItem.TryGetProperty("subject", out var subjectProp) ? subjectProp.GetString() : null,
            Start = eventItem.TryGetProperty("start", out var startProp) && startProp.TryGetProperty("dateTime", out var startDateTimeProp) ? startDateTimeProp.GetString() : null,
            End = eventItem.TryGetProperty("end", out var endProp) && endProp.TryGetProperty("dateTime", out var endDateTimeProp) ? endDateTimeProp.GetString() : null,
            IsAllDay = eventItem.TryGetProperty("isAllDay", out var isAllDayProp) && isAllDayProp.GetBoolean(),
            BodyContent = bodyContent,
            ICalUId = eventItem.TryGetProperty("iCalUId", out var iCalUIdProp) ? iCalUIdProp.GetString() : null,
            WebLink = eventItem.TryGetProperty("webLink", out var webLinkProp) ? webLinkProp.GetString() : null,
            JoinUrl = joinUrl,
            IsCancelled = eventItem.TryGetProperty("isCancelled", out var isCancelledProp) && isCancelledProp.GetBoolean(),
            ChangeKey = eventItem.TryGetProperty("changeKey", out var changeKeyProp) ? changeKeyProp.GetString() : null,
            OrganizerEmail = organizerEmail,
            OrganizerName = organizerName,
            AttendeeEmails = attendeeEmails.ToArray(),
            AttendeeNames = attendeeNames.ToArray(),
            AttendeeResponses = attendeeResponses.ToArray()
        };
    }

    public const int DefaultSubscriptionMinutes = 4200;

    public static async Task<OutlookOperationResult> CreateOutlookMeetingAsMeAsync(
        string accessToken,
        string subject,
        DateTime startDate,
        DateTime endDate,
        List<(string Email, string Name)> attendees,
        string description = "",
        bool createTeamsMeeting = true,
        bool isAllDay = false,
        string locationText = null,
        string categoryName = null,
        string timeZone = null,
        bool isPrivate = false,
        int? reminderMinutesBeforeStart = null,
        CancellationToken cancellationToken = default)
    {
        var eventJson = BuildMeetingJson(subject, startDate, endDate, attendees, description,
            createTeamsMeeting, isAllDay, locationText, categoryName, timeZone,
            includeOnlineMeetingFields: true, isPrivate: isPrivate, reminderMinutesBeforeStart: reminderMinutesBeforeStart);

        return await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            HttpMethod.Post,
            $"{GraphApi.BaseUrl}/me/events",
            eventJson,
            cancellationToken);
    }

    public static async Task<OutlookOperationResult> UpdateOutlookMeetingAsMeAsync(
        string accessToken,
        string eventId,
        string subject,
        DateTime startDate,
        DateTime endDate,
        List<(string Email, string Name)> attendees,
        string description = "",
        bool createTeamsMeeting = true,
        bool isAllDay = false,
        string locationText = null,
        string categoryName = null,
        string timeZone = null,
        bool isPrivate = false,
        int? reminderMinutesBeforeStart = null,
        CancellationToken cancellationToken = default)
    {

        var eventJson = BuildMeetingJson(subject, startDate, endDate, attendees, description,
            createTeamsMeeting, isAllDay, locationText, categoryName, timeZone,
            includeOnlineMeetingFields: false, isPrivate: isPrivate, reminderMinutesBeforeStart: reminderMinutesBeforeStart);

        return await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            new HttpMethod("PATCH"),
            $"{GraphApi.BaseUrl}/me/events/{eventId}",
            eventJson,
            cancellationToken);
    }

    public static async Task<OutlookOperationResult> CancelMeetingAsMeAsync(
        string accessToken,
        string eventId,
        string comment,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            HttpMethod.Post,
            $"{GraphApi.BaseUrl}/me/events/{eventId}/cancel",
            new Dictionary<string, object> { ["comment"] = comment ?? "" },
            cancellationToken);
    }

    public static async Task<OutlookOperationResult> DeleteMeetingAsMeAsync(
        string accessToken,
        string eventId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            HttpMethod.Delete,
            $"{GraphApi.BaseUrl}/me/events/{eventId}",
            null,
            cancellationToken);
    }

    public static async Task<OutlookEventLookup> GetEventAsMeAsync(
        string accessToken,
        string eventId,
        CancellationToken cancellationToken = default)
    {
        var url = $"{GraphApi.BaseUrl}/me/events/{eventId}?$select={EventSelectFields}";
        var request = BuildRequest(HttpMethod.Get, url, accessToken, preferTimeZone: true);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync();
            LogGraphCall(HttpMethod.Get, url, response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var error = ParseErrorResponse(response.StatusCode, body);
                if (!error.NotFound)
                    App.Log.Warning($"GetEventAsMeAsync({eventId}) failed: {error.Message}");

                return error.NotFound
                    ? OutlookEventLookup.Missing()
                    : OutlookEventLookup.Error(error.ErrorCode, error.ErrorMessage, error.Unauthorized);
            }

            var json = JsonSerializer.Deserialize<JsonElement>(body);
            return OutlookEventLookup.FromEvent(ParseEventItem(json));
        }
        catch (Exception ex)
        {

            App.Log.Warning($"GetEventAsMeAsync({eventId}) failed: {ex.Message}");
            return OutlookEventLookup.Error("TransportError", ex.Message);
        }
    }

    public static async Task<(List<CalendarBusyEvent> Events, string Error, bool Unauthorized)> ListEventsAsMeAsync(
        string accessToken,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default)
    {
        var url = $"{GraphApi.BaseUrl}/me/calendarView" +
              $"?startDateTime={Uri.EscapeDataString(from.ToString("o"))}" +
              $"&endDateTime={Uri.EscapeDataString(to.ToString("o"))}" +
              "&$select=id,subject,start,end,isAllDay,showAs,isCancelled,responseStatus&$top=200";

        var events = new List<CalendarBusyEvent>();
        try
        {
            while (!string.IsNullOrEmpty(url))
            {
                var request = BuildRequest(HttpMethod.Get, url, accessToken, preferTimeZone: true);
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync();
                LogGraphCall(HttpMethod.Get, url, response.StatusCode);

                if (!response.IsSuccessStatusCode)
                {
                    var error = ParseErrorResponse(response.StatusCode, body);
                    return (null, error.Message, error.Unauthorized);
                }

                var json = JsonSerializer.Deserialize<JsonElement>(body);
                if (json.TryGetProperty("value", out var valueArray))
                {
                    foreach (var item in valueArray.EnumerateArray())
                    {
                        var parsed = ParseBusyItem(item);
                        if (parsed != null) events.Add(parsed);
                    }
                }

                url = json.TryGetProperty("@odata.nextLink", out var nextLinkProp) ? nextLinkProp.GetString() : null;
            }
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ListEventsAsMeAsync failed: {ex.Message}");
            return (null, ex.Message, false);
        }

        return (events, null, false);
    }

    internal static CalendarBusyEvent ParseBusyItem(JsonElement item)
    {
        var start = item.TryGetProperty("start", out var startProp) && startProp.TryGetProperty("dateTime", out var startDt) ? startDt.GetString() : null;
        var end = item.TryGetProperty("end", out var endProp) && endProp.TryGetProperty("dateTime", out var endDt) ? endDt.GetString() : null;
        if (!DateTime.TryParse(start, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var startAt)
            || !DateTime.TryParse(end, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var endAt))
            return null;

        var showAs = item.TryGetProperty("showAs", out var showAsProp) ? showAsProp.GetString() : null;
        var ownResponse = item.TryGetProperty("responseStatus", out var rsProp) && rsProp.ValueKind == JsonValueKind.Object
            && rsProp.TryGetProperty("response", out var rProp) ? rProp.GetString() : null;

        return new CalendarBusyEvent
        {
            ExternalEventId = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null,
            Subject = item.TryGetProperty("subject", out var subjectProp) ? subjectProp.GetString() : null,
            Start = startAt,
            End = endAt,
            IsAllDay = item.TryGetProperty("isAllDay", out var allDayProp) && allDayProp.ValueKind == JsonValueKind.True,
            IsFree = string.Equals(showAs, EventTypes.Free, StringComparison.OrdinalIgnoreCase),
            IsCancelled = item.TryGetProperty("isCancelled", out var cancelledProp) && cancelledProp.ValueKind == JsonValueKind.True,
            SelfDeclined = string.Equals(ownResponse, "declined", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static bool IsDeltaSyncStateGone(System.Net.HttpStatusCode statusCode, string errorCode) =>
        statusCode == System.Net.HttpStatusCode.Gone
        || string.Equals(errorCode, "SyncStateNotFound", StringComparison.OrdinalIgnoreCase)
        || string.Equals(errorCode, "SyncStateInvalid", StringComparison.OrdinalIgnoreCase)
        || string.Equals(errorCode, "resyncRequired", StringComparison.OrdinalIgnoreCase)
        || string.Equals(errorCode, "fullSyncRequired", StringComparison.OrdinalIgnoreCase);

    public static async Task<(List<OutlookEventInfo> Events, string DeltaLink, bool FullResyncRequired, bool Unauthorized)> GetCalendarViewDeltaAsMeAsync(
        string accessToken,
        string deltaLink,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default)
    {
        var fullWindowUrl = $"{GraphApi.BaseUrl}/me/calendarView/delta" +
              $"?startDateTime={Uri.EscapeDataString(from.ToString("o"))}" +
              $"&endDateTime={Uri.EscapeDataString(to.ToString("o"))}" +
              $"&$select={EventSelectFields}";

        var url = !string.IsNullOrWhiteSpace(deltaLink)
            ? deltaLink
            : fullWindowUrl;

        var events = new List<OutlookEventInfo>();
        string newDeltaLink = deltaLink;
        var fullResyncRequired = false;
        var unauthorized = false;

        while (!string.IsNullOrEmpty(url))
        {
            var request = BuildRequest(HttpMethod.Get, url, accessToken, preferTimeZone: true);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync();
            LogGraphCall(HttpMethod.Get, url, response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var error = ParseErrorResponse(response.StatusCode, body);

                if (!string.IsNullOrWhiteSpace(deltaLink) && !fullResyncRequired
                    && IsDeltaSyncStateGone(response.StatusCode, error.ErrorCode))
                {
                    App.Log.Warning($"GetCalendarViewDeltaAsMeAsync: the delta token was refused ({error.Message}), "
                        + "starting over with a full window.");
                    fullResyncRequired = true;
                    newDeltaLink = null;
                    events.Clear();
                    url = fullWindowUrl;
                    continue;
                }

                unauthorized = error.Unauthorized;
                App.Log.Error($"GetCalendarViewDeltaAsMeAsync failed: {error.Message}");
                break;
            }

            var json = JsonSerializer.Deserialize<JsonElement>(body);

            if (json.TryGetProperty("value", out var valueArray))
            {
                foreach (var eventItem in valueArray.EnumerateArray())
                    events.Add(ParseEventItem(eventItem));
            }

            if (json.TryGetProperty("@odata.deltaLink", out var newDeltaLinkProp))
            {
                newDeltaLink = newDeltaLinkProp.GetString();
                url = null;
            }
            else if (json.TryGetProperty("@odata.nextLink", out var nextLinkProp))
            {
                url = nextLinkProp.GetString();
            }
            else
            {
                url = null;
            }
        }

        return (events, newDeltaLink, fullResyncRequired, unauthorized);
    }

    public static async Task<OutlookOperationResult> CreateEventSubscriptionAsMeAsync(
        string accessToken,
        string notificationUrl,
        DateTime? expirationDateTime = null,
        string clientState = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveClientState = string.IsNullOrWhiteSpace(clientState) ? Guid.NewGuid().ToString("N") : clientState;
        var effectiveExpiration = expirationDateTime ?? DateTime.UtcNow.AddMinutes(DefaultSubscriptionMinutes);

        var subscriptionJson = new Dictionary<string, object>
        {
            ["changeType"] = "created,updated,deleted",
            ["notificationUrl"] = notificationUrl,
            ["resource"] = "/me/events",
            ["expirationDateTime"] = effectiveExpiration.ToUniversalTime().ToString("o"),
            ["clientState"] = effectiveClientState,
        };

        var result = await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            HttpMethod.Post,
            $"{GraphApi.BaseUrl}/subscriptions",
            subscriptionJson,
            cancellationToken);

        if (result.Success)
        {
            if (result.ExpiresAt == default) result.ExpiresAt = effectiveExpiration;
            if (string.IsNullOrWhiteSpace(result.ClientState)) result.ClientState = effectiveClientState;
        }

        return result;
    }

    public static async Task<OutlookOperationResult> RenewSubscriptionAsMeAsync(
        string accessToken,
        string subscriptionId,
        DateTime newExpirationDateTime,
        CancellationToken cancellationToken = default)
    {
        var updateJson = new Dictionary<string, object>
        {
            ["expirationDateTime"] = newExpirationDateTime.ToUniversalTime().ToString("o"),
        };

        var result = await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            new HttpMethod("PATCH"),
            $"{GraphApi.BaseUrl}/subscriptions/{subscriptionId}",
            updateJson,
            cancellationToken);

        if (result.Success && result.ExpiresAt == default)
            result.ExpiresAt = newExpirationDateTime;

        return result;
    }

    public static async Task<OutlookOperationResult> DeleteSubscriptionAsMeAsync(
        string accessToken,
        string subscriptionId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteGraphRequestWithTokenAsync(
            accessToken,
            HttpMethod.Delete,
            $"{GraphApi.BaseUrl}/subscriptions/{subscriptionId}",
            null,
            cancellationToken);
    }

    private static OutlookOperationResult ParseErrorResponse(System.Net.HttpStatusCode statusCode, string json)
    {
        string code = "UnknownError";
        string message = "An unknown error occurred.";

        try
        {
            var doc = JsonSerializer.Deserialize<JsonElement>(json);
            if (doc.TryGetProperty("error", out var error))
            {
                code = error.GetProperty("code").GetString() ?? code;
                message = error.GetProperty("message").GetString() ?? message;
            }
        }
        catch (Exception ex)
        {
            message = $"Failed to parse error response: {ex}";
        }

        return new OutlookOperationResult
        {
            Success = false,
            StatusCode = (int)statusCode,
            ErrorCode = code,
            ErrorMessage = message,
            NotFound = statusCode == System.Net.HttpStatusCode.NotFound
        };
    }
}
