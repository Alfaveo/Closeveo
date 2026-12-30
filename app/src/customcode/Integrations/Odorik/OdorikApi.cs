namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;

public class OdorikApi
{

    private static readonly HttpClient Http = new HttpClient(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(100);

    public OdorikDto.CallResult MakeHumanToHumanCall(
        string callerPhone,
        string recipientPhone,
        string line = null)
    {
        var odorik = TenantConfig.AmbientOdorik();
        string baseUrl = odorik.BaseUrl;
        string login = odorik.Login;
        string password = odorik.Password;

        var fields = new List<KeyValuePair<string, string>>
        {
            new("user",      login),
            new("password",  password),
            new("caller",    callerPhone),
            new("recipient", recipientPhone),
        };

        if (!string.IsNullOrEmpty(line))
            fields.Add(new("line", line));

        using var cts = new System.Threading.CancellationTokenSource(RequestTimeout);
        using var response = Http
            .PostAsync($"{baseUrl}/api/v1/callback", new FormUrlEncodedContent(fields), cts.Token)
            .GetAwaiter().GetResult();

        string body = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();

        App.Log.Info($"Odorik callback response: {body}");

        if (!response.IsSuccessStatusCode)
        {
            return new OdorikDto.CallResult
            {
                Success = false,
                ErrorMessage = $"HTTP {response.StatusCode}",
                RawProviderResponse = body
            };
        }

        bool success = body.Contains("callback_ordered", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("successfully_enqueued", StringComparison.OrdinalIgnoreCase);

        return new OdorikDto.CallResult
        {
            Success = success,
            CallId = null,
            ErrorMessage = success ? null : body,
            RawProviderResponse = body
        };
    }

    public static readonly TimeSpan CallHistoryWindow = TimeSpan.FromHours(72);

    public const int MaxCallsPerRequest = 2000;

    public const int MaxPagesPerFetch = 10;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> FloorByAccount =
        new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    public sealed class CallPage
    {
        public List<OdorikDto.Call> Calls = new List<OdorikDto.Call>();

        public int? TotalPages;
    }

    public List<OdorikDto.Call> RecentCalls()
    {
        var account = TenantConfig.AmbientOdorik().Login ?? "";
        FloorByAccount.TryGetValue(account, out var known);

        var calls = ReadRecent(known, DateTime.UtcNow,
            since => GetCallsPage($"&since_id={since}"),
            (fromUtc, toUtc, page) => GetCallsPage(
                $"&from={Uri.EscapeDataString(IsoUtc(fromUtc))}&to={Uri.EscapeDataString(IsoUtc(toUtc))}&page={page}"),
            out var floor);

        if (floor > known)
        {
            App.Log.Debug($"OdorikApi: call-history floor moved to id {floor} (calls older than {CallHistoryWindow.TotalHours:0} h).");
            FloorByAccount[account] = floor;
        }

        return calls;
    }

    public static List<OdorikDto.Call> ReadRecent(long known, DateTime nowUtc,
        Func<long, CallPage> byId, Func<DateTime, DateTime, int, CallPage> byDate, out long floor)
    {
        var cutoffUtc = nowUtc - CallHistoryWindow;
        List<OdorikDto.Call> calls;
        string how;

        if (known > 0)
        {
            calls = ReadAllPages(byId, known, byIdCursor: true, $"since id {known}");
            how = $"since id {known}";
        }
        else
        {

            var toUtc = nowUtc.AddDays(1);
            string doubt = null;
            bool failed = false;
            calls = new List<OdorikDto.Call>();
            try
            {
                calls = ReadAllPages(page => byDate(cutoffUtc, toUtc, (int)page), 1, byIdCursor: false,
                    $"{IsoUtc(cutoffUtc)} - {IsoUtc(toUtc)}");

                if (calls.Count == 0)
                    doubt = "it listed no call";
                else if (calls.Any(c => c.Date != default && ToUtc(c.Date) < cutoffUtc.AddHours(-1)))
                {
                    doubt = "it listed calls older than the window, so the range was not applied";
                    failed = true;
                }
            }
            catch (Exception ex)
            {
                doubt = $"it failed: {ex.Message}";
                failed = true;
            }

            if (doubt == null)
            {
                how = $"since {cutoffUtc:yyyy-MM-dd HH:mm} UTC (first fetch of this account, by date)";
            }
            else
            {

                var message = $"OdorikApi: the first read of this account by date ({IsoUtc(cutoffUtc)} - {IsoUtc(toUtc)}) "
                    + $"is not usable, {doubt}; falling back to the list by id from 0, page by page.";
                if (failed) App.Log.Warning(message);
                else App.Log.Info(message);

                calls = ReadAllPages(byId, 0, byIdCursor: true, "since id 0 (fallback)");
                how = "since id 0 (fallback after the read by date)";
            }
        }

        App.Log.Debug($"OdorikApi: {calls.Count} call(s) listed {how}, newest {NewestDate(calls)}.");

        floor = NextFloor(known, calls, cutoffUtc);
        return calls;
    }

    public static long NextFloor(long known, IReadOnlyCollection<OdorikDto.Call> calls, DateTime cutoffUtc)
    {
        long floor = known;
        foreach (var c in calls)
        {
            var utc = c.Date == default ? default : ToUtc(c.Date);
            if (utc != default && utc < cutoffUtc && c.Id > floor)
                floor = c.Id;
        }

        if (floor == 0 && calls.Count > 0)
            floor = Math.Max(0, calls.Min(c => c.Id) - 1);

        return floor;
    }

    public static string NewestDate(IEnumerable<OdorikDto.Call> calls)
    {
        var newest = calls.Where(c => c.Date != default).Select(c => (DateTime?)ToUtc(c.Date)).DefaultIfEmpty(null).Max();
        return newest.HasValue
            ? newest.Value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " UTC"
            : "-";
    }

    private static DateTime ToUtc(DateTime d) => d.Kind == DateTimeKind.Utc ? d : d.ToUniversalTime();

    public static List<OdorikDto.Call> ReadAllPages(Func<long, CallPage> fetch, long first, bool byIdCursor, string what)
    {
        var all = new List<OdorikDto.Call>();
        var cursor = first;
        for (int page = 1; page <= MaxPagesPerFetch; page++)
        {
            CallPage response;
            try
            {
                response = fetch(cursor) ?? new CallPage();
            }
            catch (Exception ex) when (page > 1)
            {
                App.Log.Info($"OdorikApi: page {page} of the call list {what} failed ({ex.Message}); taken as its end ({all.Count} calls).");
                return all;
            }

            var batch = response.Calls ?? new List<OdorikDto.Call>();
            all.AddRange(batch);
            if (batch.Count < MaxCallsPerRequest)
                return all;
            if (!byIdCursor && response.TotalPages.HasValue && page >= response.TotalPages.Value)
                return all;

            var next = byIdCursor ? batch.Max(c => c.Id) : cursor + 1;
            if (byIdCursor && next <= cursor)
            {
                App.Log.Warning($"OdorikApi: the call list {what} returned a full page that did not move past id {cursor} "
                    + $"({all.Count} calls); stopped so as not to loop, the newest calls may be missing.");
                return all;
            }
            cursor = next;
        }

        App.Log.Warning($"OdorikApi: the call list {what} still had a full page after {MaxPagesPerFetch} page(s) "
            + $"({all.Count} calls), the newest calls may be missing.");
        return all;
    }

    private static string IsoUtc(DateTime utc)
        => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private CallPage GetCallsPage(string query)
    {
        var odorik = TenantConfig.AmbientOdorik();
        string baseUrl = odorik.BaseUrl;
        string login = odorik.Login;
        string password = odorik.Password;

        string url = $"{baseUrl}/api/v1/calls.json" +
                     $"?user={Uri.EscapeDataString(login)}" +
                     $"&password={Uri.EscapeDataString(password)}" +
                     query +
                     $"&sip_ids=true";

        using var cts = new System.Threading.CancellationTokenSource(RequestTimeout);
        using var response = Http.GetAsync(url, cts.Token).GetAwaiter().GetResult();
        string body = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Odorik calls error: {response.StatusCode}\n{body}");

        if (!body.TrimStart().StartsWith("["))
            throw new InvalidOperationException($"Odorik calls error: {body.Substring(0, Math.Min(body.Length, 200)).Trim()}");

        int? totalPages = null;
        if (response.Headers.TryGetValues("Odorik-Pages", out var pagesHeader)
            && int.TryParse(pagesHeader.FirstOrDefault(), out var pages))
            totalPages = pages;

        App.Log.Debug($"RAW calls (newest): {body.Substring(Math.Max(0, body.Length - 2000))}");

        return new CallPage
        {
            Calls = JsonSerializer.Deserialize<List<OdorikDto.Call>>(body) ?? new List<OdorikDto.Call>(),
            TotalPages = totalPages,
        };
    }

    public OdorikDto.Call FindCallByActiveCallId(string activeCallId)
    {
        if (!long.TryParse(activeCallId, out var acid))
            return null;

        return RecentCalls().FirstOrDefault(c => c.ActiveCallId == acid);
    }

    public async Task<long?> FindActiveCallIdAsync(params string[] destinationNumbers)
    {
        var odorik = TenantConfig.AmbientOdorik();
        string baseUrl = odorik.BaseUrl;
        string login = odorik.Login;
        string password = odorik.Password;

        var url = $"{baseUrl}/api/v1/active_calls.json" +
                  $"?user={Uri.EscapeDataString(login)}" +
                  $"&password={Uri.EscapeDataString(password)}";

        using var cts = new System.Threading.CancellationTokenSource(RequestTimeout);
        using var response = await Http.GetAsync(url, cts.Token);
        var body = await response.Content.ReadAsStringAsync(cts.Token);

        if (!response.IsSuccessStatusCode)
        {
            App.Log.Warning($"active_calls failed: HTTP {response.StatusCode}");
            return null;
        }

        List<OdorikDto.OdorikActiveCall> activeCalls;
        try
        {
            activeCalls = JsonSerializer.Deserialize<List<OdorikDto.OdorikActiveCall>>(body);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Failed to parse active_calls: {ex.Message}");
            return null;
        }

        if (activeCalls == null || activeCalls.Count == 0) return null;

        foreach (var c in activeCalls)
            App.Log.Info($"ACTIVE: id={c.Id} src={c.SourceNumber} dst={c.DestinationNumber} answered={c.AnswerDate?.ToString() ?? "NULL"}");

        foreach (var destination in destinationNumbers.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            var match = activeCalls
                .Where(c => SameDestination(c.DestinationNumber, destination))
                .OrderByDescending(c => c.StartDate)
                .FirstOrDefault();

            if (match != null)
            {
                App.Log.Info($"Match (destination={destination}): {match.Id}");
                return match.Id;
            }
        }

        App.Log.Info($"Match (destinations={string.Join(", ", destinationNumbers)}): none");
        return null;
    }

    private static bool SameDestination(string actual, string expected)
        => PhoneUtils.Same(actual, expected)
           || string.Equals((actual ?? "").Trim().TrimStart('*'), (expected ?? "").Trim().TrimStart('*'),
                            StringComparison.OrdinalIgnoreCase);

}
