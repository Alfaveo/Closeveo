namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

public class TwilioApi
{

    private static readonly HttpClient Http = new HttpClient(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(100);

    private sealed class TwilioSession : IDisposable
    {
        private readonly AuthenticationHeaderValue _auth;

        public TwilioSession(AuthenticationHeaderValue auth) { _auth = auth; }

        public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(HttpMethod.Get, url, null);

        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content) => SendAsync(HttpMethod.Post, url, content);

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent content)
        {
            using var request = new HttpRequestMessage(method, url) { Content = content };
            request.Headers.Authorization = _auth;
            using var cts = new System.Threading.CancellationTokenSource(RequestTimeout);
            return await Http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }

        public void Dispose() { }
    }

    private static TwilioSession CreateClient()
    {
        var twilio = TenantConfig.AmbientTwilio();
        string authTokenSid = twilio.TokenSid;
        string authToken = twilio.TokenSecret;

        return new TwilioSession(new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{authTokenSid}:{authToken}"))));
    }

    public class RecordingNotReadyException : Exception
    {
        public RecordingNotReadyException(string message) : base(message) { }
    }

    public TwilioDto.MakeCall MakeHumanToHumanCall(
        string salesmanPhone,
        string callerPhone,
        string customerPhone,
        string callReason,
        Guid? activityId = null)
    {
        string accountSid = TenantConfig.AmbientTwilio().AccountSid;

        using var client = CreateClient();

        var callbackUrl = TwilioWebhook.BuildCallbackUrl(null, activityId, "outbound");
        var callbackAttr = System.Security.SecurityElement.Escape(callbackUrl);
        var customerPhoneXml = System.Security.SecurityElement.Escape(customerPhone);

        string twiml = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <Response>
                    <Dial record="record-from-answer"
                          recordingStatusCallback="{callbackAttr}"
                          recordingStatusCallbackMethod="POST"
                          recordingStatusCallbackEvent="completed">
                        <Number>{customerPhoneXml}</Number>
                    </Dial>
                </Response>
                """;

        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("To",         salesmanPhone),
            new KeyValuePair<string, string>("From",       callerPhone),
            new KeyValuePair<string, string>("CallReason", callReason),
            new KeyValuePair<string, string>("Twiml",      twiml)
        });

        var response = client
            .PostAsync($"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Calls.json", content)
            .GetAwaiter().GetResult();

        string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Twilio error: {response.StatusCode}\n{body}");

        return JsonSerializer.Deserialize<TwilioDto.MakeCall>(body)
            ?? throw new InvalidOperationException("Empty response");
    }

    public TwilioDto.Recording GetRecording(string callSid, string knownRecordingSid = null)
    {
        string accountSid = TenantConfig.AmbientTwilio().AccountSid;

        using var client = CreateClient();

        string recordSid = string.IsNullOrWhiteSpace(knownRecordingSid)
            ? GetRecordingSid(client, accountSid, callSid)
            : knownRecordingSid;

        string mp3Url = $"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Recordings/{recordSid}.mp3";
        App.Log.Debug($"Url: {mp3Url}");

        var response = client
            .GetAsync(mp3Url)
            .GetAwaiter().GetResult();

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new RecordingNotReadyException($"Recording {recordSid} for CallSid {callSid} is not available yet");

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Twilio error: {(int)response.StatusCode} {response.StatusCode}");

        return new TwilioDto.Recording
        {
            CallSid = callSid,
            RecordSid = recordSid,
            Data = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        };
    }

    private static string GetRecordingSid(TwilioSession client, string accountSid, string callSid)
    {
        var sid = FindRecordingSid(client, accountSid, callSid);
        if (sid != null)
            return sid;

        foreach (var childSid in GetChildCallSids(client, accountSid, callSid))
        {
            sid = FindRecordingSid(client, accountSid, childSid);
            if (sid != null)
            {
                App.Log.Debug($"Twilio: recording for CallSid {callSid} found on child leg {childSid}");
                return sid;
            }
        }

        throw new RecordingNotReadyException($"No recordings found for CallSid {callSid} (including child legs)");
    }

    private static string FindRecordingSid(TwilioSession client, string accountSid, string callSid)
    {
        string url = $"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Recordings.json?CallSid={Uri.EscapeDataString(callSid)}";

        var response = client.GetAsync(url).GetAwaiter().GetResult();
        string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Twilio Recordings list error: {(int)response.StatusCode} {response.StatusCode}\n{body}");

        var list = JsonSerializer.Deserialize<TwilioDto.RecordingsList>(body);

        if (list == null || list.Recordings.Count == 0)
            return null;

        return list.Recordings
            .OrderByDescending(r => ParseTwilioDate(r.DateCreated))
            .First()
            .Sid;
    }

    private static readonly string[] TwilioDateFormats =
    {
        "ddd, dd MMM yyyy HH:mm:ss zzz",
        "ddd, dd MMM yyyy HH:mm:ss K",
    };

    internal static DateTimeOffset ParseTwilioDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DateTimeOffset.MinValue;

        var text = System.Text.RegularExpressions.Regex.Replace(value.Trim(), @"([+-]\d{2})(\d{2})$", "$1:$2");

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        const System.Globalization.DateTimeStyles styles = System.Globalization.DateTimeStyles.AssumeUniversal;

        if (DateTimeOffset.TryParseExact(text, TwilioDateFormats, invariant, styles, out var exact))
            return exact;

        if (DateTimeOffset.TryParse(text, invariant, styles, out var loose))
            return loose;

        App.Log.Warning($"Twilio: could not parse the recording date '{value}'; it will sort as the oldest.");
        return DateTimeOffset.MinValue;
    }

    private static List<string> GetChildCallSids(TwilioSession client, string accountSid, string parentCallSid)
    {
        try
        {
            string url = $"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Calls.json?ParentCallSid={Uri.EscapeDataString(parentCallSid)}";

            var response = client.GetAsync(url).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                return new List<string>();

            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var list = JsonSerializer.Deserialize<TwilioDto.CallsList>(body);

            return list?.Calls.Select(c => c.Sid).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                ?? new List<string>();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Twilio: could not list child calls for {parentCallSid}: {ex.Message}");
            return new List<string>();
        }
    }
}

public static class VoipApi
{

    public sealed record Result(bool Success, string CallId, string ErrorMessage);

    private const int ActiveCallPolls = 3;

    public const string ClickToCallCode = "ClickToCall";

    public static ActivitySource ClickToCallSource()
    {
        try
        {
            return typeof(ActivitySource).GetProperty(ClickToCallCode,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                ?.GetValue(null) as ActivitySource;
        }
        catch (Exception ex)
        {
            App.Log.Error("VoipApi: the ActivitySource '" + ClickToCallCode + "' could not be read", ex);
            return null;
        }
    }

    public static bool IsClickToCall(Activity activity) =>
        activity?.Source?.Code == ClickToCallCode;

    private static bool IsE164(string phone)
    {
        var p = (phone ?? "").Replace(" ", "");
        return p.Length > 1 && p.StartsWith("+") && p.Substring(1).All(char.IsDigit);
    }

    public static string ValidateSetup(AppUser user, string customerPhone)
    {

        if (user == null)
            return App.Translations.Calls.SetupNoUser;

        if (string.IsNullOrWhiteSpace(customerPhone))
            return App.Translations.Calls.SetupNoCustomerPhone;

        if (!IsE164(customerPhone))
            return Texts.Format(App.Translations.Calls.SetupCustomerPhoneFormat, customerPhone);

        if (!IsE164(user.MyPhoneNumber))
        {
            App.Log.Debug($"Salesman own number: {user.MyPhoneNumber}");
            return App.Translations.Calls.SetupOwnPhone;
        }

        if (string.IsNullOrWhiteSpace(user.OutgoingNumber) && string.IsNullOrWhiteSpace(user.SipName))
            return App.Translations.Calls.SetupOutgoingNumber;

        return null;
    }

    private static string NoSpaces(string phone) => (phone ?? "").Replace(" ", "");

    private static string ToOdorik(string phone) =>
        string.IsNullOrWhiteSpace(phone) ? "" : "00" + phone.Trim().Replace(" ", "").TrimStart('+');

    public static string OdorikLineId(AppUser user)
        => string.IsNullOrWhiteSpace(user?.SipName) ? "" : user.SipName.Trim();

    public static string OdorikLineAddress(AppUser user)
    {
        var lineId = OdorikLineId(user);
        if (lineId.Length > 0)
            return lineId.All(char.IsDigit) ? "*" + lineId : lineId;

        return ToOdorik(user?.OutgoingNumber);
    }

    public static AppUser OwnerOfLine(AppDatabase db, long? line)
        => OwnerOfLine(db, line?.ToString());

    public static AppUser OwnerOfLine(AppDatabase db, string lineId)
    {
        if (db == null || string.IsNullOrWhiteSpace(lineId))
            return null;

        var wanted = lineId.Trim().TrimStart('*');
        return UsersInOrder(db).FirstOrDefault(u => OdorikLineId(u) == wanted);
    }

    private static IEnumerable<AppUser> UsersInOrder(AppDatabase db)
        => LineUsers(db).AsEnumerable().OrderBy(u => u.DateCreated).ThenBy(u => u.Name);

    private static IQueryable<AppUser> LineUsers(AppDatabase db)
    {
        var tenant = TenantMatch.TenantOf(db);
        if (tenant == null) return TenantMatch.Users(db);
        return TenantMatch.Users(db).Where(u => u.HomeTenant == tenant || (u.HomeTenant == null && u.CurrentTenant == tenant));
    }

    public static AppUser OwnerOfNumber(AppDatabase db, string number)
    {
        if (db == null || string.IsNullOrWhiteSpace(number))
            return null;

        var trimmed = number.Trim();
        if (trimmed.StartsWith("*"))
            return OwnerOfLine(db, trimmed);

        var users = UsersInOrder(db).ToList();
        return users.FirstOrDefault(u => PhoneUtils.Same(u.OutgoingNumber, trimmed))
            ?? users.FirstOrDefault(u => PhoneUtils.Same(u.MyPhoneNumber, trimmed));
    }

    public static bool IsOurLineNumber(AppDatabase db, string number)
        => MatchesAnyUserNumber(db, number, lineOnly: true);

    public static bool IsOurNumber(AppDatabase db, string number)
        => MatchesAnyUserNumber(db, number, lineOnly: false);

    private static bool MatchesAnyUserNumber(AppDatabase db, string number, bool lineOnly)
    {
        if (db == null || string.IsNullOrWhiteSpace(number))
            return false;

        var trimmed = number.Trim();
        if (!lineOnly && trimmed.StartsWith("*") && trimmed.Length > 1)
        {
            var lineId = trimmed.Substring(1);
            if (LineUsers(db).AsEnumerable().Any(u => OdorikLineId(u) == lineId))
                return true;
        }

        if (string.IsNullOrEmpty(PhoneUtils.Normalize(number)))
            return false;

        return LineUsers(db)
            .AsEnumerable()
            .Any(u => PhoneUtils.Same(u.OutgoingNumber, number)
                   || (!lineOnly && PhoneUtils.Same(u.MyPhoneNumber, number)));
    }

    public static string ResolvePhone(string given, Activity activity, Deal deal)
    {
        if (!string.IsNullOrWhiteSpace(given))
            return given;

        return activity?.Contact?.Phone
            ?? activity?.Deal?.Contact?.Phone
            ?? deal?.Contact?.Phone
            ?? "";
    }

    public static Result PlaceOn(AppDatabase db, AppUser user, string phone, Activity activity)
    {
        var call = Place(user, phone, activity.Id);

        if (!call.Success)
            activity.ErrorMessage = call.ErrorMessage;
        else
            activity.VoipCallId = call.CallId;

        db.SaveChanges();

        App.Log.Debug($"VoipApi.PlaceOn: provider {user.VoipProvider?.Name ?? "-"}, activity {activity.Id}, "
            + (call.Success ? $"callId '{call.CallId}'" : $"failed: {call.ErrorMessage}"));

        return call;
    }

    public static Result Place(AppUser user, string customerPhone, Guid? activityId)
    {
        try
        {
            if (user.VoipProvider == VoipProvider.Twilio)
            {
                var twilioResult = new TwilioApi().MakeHumanToHumanCall(
                    salesmanPhone: NoSpaces(user.MyPhoneNumber),
                    callerPhone: NoSpaces(user.OutgoingNumber),
                    customerPhone: NoSpaces(customerPhone),
                    callReason: "Click to call",
                    activityId: activityId);

                return new Result(true, twilioResult.Sid, null);
            }

            if (user.VoipProvider == VoipProvider.Odorik)
            {
                var salesmanPhone = ToOdorik(user.MyPhoneNumber);
                var odorikCustomerPhone = ToOdorik(customerPhone);

                var lineId = OdorikLineId(user);
                var lineAddress = OdorikLineAddress(user);
                var publicNumber = ToOdorik(user.OutgoingNumber);
                var api = new OdorikApi();

                if (string.IsNullOrEmpty(lineId))
                    App.Log.Warning($"Odorik: user '{user.Name}' has no line id (Sip Name) — the call goes out on the account's default line, so the customer may see another line's number");

                var result = api.MakeHumanToHumanCall(lineAddress, odorikCustomerPhone, lineId);

                if (!result.Success && publicNumber.Length > 0 && publicNumber != lineAddress)
                {
                    App.Log.Warning($"Odorik: callback from line address '{lineAddress}' was refused ({result.ErrorMessage}), retrying from the line's public number {publicNumber}");
                    lineAddress = publicNumber;
                    result = api.MakeHumanToHumanCall(lineAddress, odorikCustomerPhone, lineId);
                }

                if (!result.Success)
                    return new Result(false, null, $"Failed to start the call: {result.ErrorMessage}");

                long? activeCallId = null;
                for (int i = 0; i < ActiveCallPolls && activeCallId == null; i++)
                {
                    System.Threading.Thread.Sleep(2000);
                    activeCallId = api.FindActiveCallIdAsync(publicNumber, lineAddress, salesmanPhone).GetAwaiter().GetResult();
                }

                var externalCallId = activeCallId?.ToString() ?? "";

                if (string.IsNullOrEmpty(externalCallId))
                    App.Log.Warning($"Odorik: the call was started, but the call id could not be obtained within {ActiveCallPolls * 2} s "
                        + $"(activity {activityId?.ToString() ?? "-"}) — the recording will be matched by the customer's number instead");

                return new Result(true, externalCallId, null);
            }

            return new Result(false, null, $"Unsupported VoIP provider: {user.VoipProvider?.Name ?? "-"}");
        }
        catch (Exception ex)
        {
            App.Log.Error($"VoipApi.Place ({user.VoipProvider?.Name ?? "-"}): placing the call failed", ex);
            return new Result(false, null, $"Failed to start the call: {ex.Message}");
        }
    }
}
