namespace Closeveo;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;

public sealed class FetchResult
{
    public bool Ok;
    public int Status;
    public string Url;

    public string FinalUrl;
    public string ContentType;
    public string Body = "";

    public byte[] Bytes;
    public bool Truncated;
    public string Error;
    public long Ms;
}

public static class HttpFetcher
{
    public const string UserAgent = "CloseveoResearch/1.0 (+https://www.closeveo.com)";

    public const string RobotsToken = "CloseveoResearch";
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxRedirects = 3;
    internal static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan HostInterval = TimeSpan.FromSeconds(1);

    private static readonly string[] AllowedTypes =
        { "text/html", "application/xhtml+xml", "text/plain", "application/xml", "text/xml" };

    internal static readonly string[] ImageTypes = { "image/png", "image/jpeg", "image/gif", "image/webp" };

    internal static Func<bool> Enabled = () => true;

    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> SendOverride = null;
    internal static Func<string, CancellationToken, Task<IPAddress[]>> Resolve = (host, ct) => Dns.GetHostAddressesAsync(host, ct);

    static HttpFetcher() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly SemaphoreSlim Parallel = new SemaphoreSlim(4);
    private static readonly ConcurrentDictionary<string, DateTime> LastByHost = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private static readonly object HostGate = new object();

    private static readonly HttpClient Client = new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),

        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? new[] { literal } : await Resolve(host, ct).ConfigureAwait(false);
            var allowed = addresses.Where(SsrfGuard.IsPublicAddress).ToArray();
            if (allowed.Length == 0)
                throw new HttpRequestException($"'{host}' resolves to no public address");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public static FetchResult Fetch(string url, bool respectRobots = true, CancellationToken cancel = default) =>
        FetchAsync(url, respectRobots, cancel).GetAwaiter().GetResult();

    public static Task<FetchResult> FetchAsync(string url, bool respectRobots = true, CancellationToken cancel = default) =>
        FetchCore(url, respectRobots, image: false, cancel);

    public static FetchResult FetchImage(string url, CancellationToken cancel = default) =>
        FetchCore(url, respectRobots: true, image: true, cancel).GetAwaiter().GetResult();

    private static async Task<FetchResult> FetchCore(string url, bool respectRobots, bool image, CancellationToken cancel)
    {
        var result = new FetchResult { Url = url };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (!Enabled())
            return Fail(result, App.Translations.Research.ResearchSwitchedOffFeatureResearch, watch);

        var current = url;
        for (var hop = 0; ; hop++)
        {
            if (!SsrfGuard.IsAllowedUrl(current, out var uri, out var reason))
                return Fail(result, reason, watch);
            if (respectRobots && !uri.AbsolutePath.Equals("/robots.txt", StringComparison.OrdinalIgnoreCase)
                && !RobotsTxt.IsAllowed(uri, cancel))
                return Fail(result, Texts.Format(App.Translations.Research.RobotsTxtDoesAllow, uri.Host, uri.AbsolutePath), watch);

            await Throttle(uri.Host, cancel).ConfigureAwait(false);
            await Parallel.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                cts.CancelAfter(PageTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", image
                    ? string.Join(",", ImageTypes)
                    : "text/html,application/xhtml+xml,text/plain;q=0.9,application/xml;q=0.8");
                request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

                using var response = SendOverride != null
                    ? await SendOverride(request, cts.Token).ConfigureAwait(false)
                    : await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                var status = (int)response.StatusCode;
                if (status >= 300 && status < 400 && response.Headers.Location != null)
                {
                    if (hop >= MaxRedirects)
                        return Fail(result, Texts.Format(App.Translations.Research.MoreThanRedirects, MaxRedirects), watch, status);
                    current = new Uri(uri, response.Headers.Location).ToString();
                    continue;
                }

                result.Status = status;
                result.FinalUrl = uri.ToString();
                if (status < 200 || status >= 300)
                    return Fail(result, $"HTTP {status}", watch, status);

                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                result.ContentType = mediaType;
                if (image && !ImageTypes.Contains(mediaType))
                    return Fail(result, Texts.Format(App.Translations.Research.ContentTypeImage, mediaType), watch, status);
                if (!image && mediaType.Length > 0 && !AllowedTypes.Contains(mediaType))
                    return Fail(result, Texts.Format(App.Translations.Research.ContentTypeTextPage, mediaType), watch, status);

                var (bytes, truncated) = await ReadLimited(response, cts.Token).ConfigureAwait(false);
                result.Truncated = truncated;
                if (image)
                {
                    if (truncated)
                        return Fail(result, Texts.Format(App.Translations.Research.ImageOverMb, MaxBytes / 1024 / 1024), watch, status);
                    result.Bytes = bytes;
                    result.Ok = true;
                    result.Ms = watch.ElapsedMilliseconds;
                    return result;
                }
                result.Body = Decode(bytes, response.Content.Headers.ContentType?.CharSet);
                result.Ok = true;
                result.Ms = watch.ElapsedMilliseconds;
                return result;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                return Fail(result, Texts.Format(App.Translations.Research.AnswerWithinS, PageTimeout.TotalSeconds), watch);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is SocketException || ex is UriFormatException)
            {
                return Fail(result, ex.Message, watch);
            }
            finally
            {
                Parallel.Release();
            }
        }
    }

    private static FetchResult Fail(FetchResult r, string error, System.Diagnostics.Stopwatch watch, int status = 0)
    {
        r.Ok = false;
        r.Error = error;
        if (status != 0) r.Status = status;
        r.Ms = watch.ElapsedMilliseconds;
        return r;
    }

    private static async Task Throttle(string host, CancellationToken cancel)
    {
        TimeSpan wait;
        lock (HostGate)
        {
            var now = DateTime.UtcNow;
            var next = LastByHost.TryGetValue(host, out var last) ? last + HostInterval : now;
            if (next < now) next = now;
            LastByHost[host] = next;
            wait = next - now;
        }
        if (wait > TimeSpan.Zero && SendOverride == null)
            await Task.Delay(wait, cancel).ConfigureAwait(false);
    }

    private static async Task<(byte[] bytes, bool truncated)> ReadLimited(HttpResponseMessage response, CancellationToken cancel)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancel).ConfigureAwait(false);
            if (read == 0)
                return (buffer.ToArray(), false);
            var room = MaxBytes - (int)buffer.Length;
            if (read >= room)
            {
                buffer.Write(chunk, 0, Math.Max(0, room));
                return (buffer.ToArray(), true);
            }
            buffer.Write(chunk, 0, read);
        }
    }

    private static string Decode(byte[] bytes, string charset)
    {
        Encoding encoding = null;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { encoding = Encoding.GetEncoding(charset.Trim('"', ' ')); }
            catch (ArgumentException) { encoding = null; }
        }

        if (encoding == null)
        {
            var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
            var m = System.Text.RegularExpressions.Regex.Match(head, @"charset\s*=\s*[""']?([A-Za-z0-9_\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                try { encoding = Encoding.GetEncoding(m.Groups[1].Value); }
                catch (ArgumentException) { encoding = null; }
            }
        }
        return (encoding ?? Encoding.UTF8).GetString(bytes);
    }

    internal static void ResetThrottle() => LastByHost.Clear();
}
