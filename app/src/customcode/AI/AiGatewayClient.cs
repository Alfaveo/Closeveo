namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public static class AiGatewayClient
{

    internal sealed class GatewayConfig
    {
        public bool Enabled;
        public string BaseUrl;
        public string ApiKey;
    }

    internal static Func<GatewayConfig> FeatureConfig = () =>
    {
        var s = TenantConfig.AiGatewayOf(AiCostLedger.CurrentTenantId ?? TenantConfig.AmbientTenantId());
        return new GatewayConfig { Enabled = s.Enabled, BaseUrl = s.BaseUrl, ApiKey = s.ApiKey };
    };

    internal static Action<string> LogDebug = m => App.Log.Debug(m);
    internal static Action<string> LogWarning = m => App.Log.Warning(m);
    internal static Action<string> LogError = m => App.Log.Error(m);

    private static GatewayConfig Feature()
    {
        try
        {
            return FeatureConfig() ?? new GatewayConfig();
        }
        catch (Exception)
        {

            return new GatewayConfig();
        }
    }

    public static string BaseUrl
    {
        get
        {
            var url = (Trimmed(Feature().BaseUrl) ?? "").TrimEnd('/');
            if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                url = url.Substring(0, url.Length - 3);
            return url;
        }
    }

    public static bool IsConfigured
    {
        get
        {
            try
            {
                RequireKey();
                RequireBaseUrl();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    private static string RequireBaseUrl()
    {
        var url = BaseUrl;
        if (url.Length == 0)
            throw new AiGatewayException(App.Translations.AI.GatewayNoBaseUrl)
            {
                Kind = AiGatewayErrorKind.Auth,
            };
        return url;
    }

    private static string Trimmed(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string RequireKey()
    {
        var f = Feature();
        if (!f.Enabled)
            throw new AiGatewayException(App.Translations.AI.GatewayDisabled)
            {
                Kind = AiGatewayErrorKind.Auth,
            };
        var key = Trimmed(f.ApiKey);
        if (key == null)
            throw new AiGatewayException(App.Translations.AI.GatewayNoKey)
            {
                Kind = AiGatewayErrorKind.Auth,
            };
        return key;
    }

    public static readonly string[] ReasoningEfforts = { "none", "minimal", "low", "medium", "high", "xhigh", "max" };

    public static (string Prefix, string Bare) SplitModel(string routed)
    {
        if (string.IsNullOrWhiteSpace(routed))
            return (null, null);
        var r = routed.Trim();
        var slash = r.IndexOf('/');
        return slash <= 0
            ? (null, r)
            : (r.Substring(0, slash).Trim().ToLowerInvariant(), r.Substring(slash + 1).Trim());
    }

    public static string ProviderOf(string model) => SplitModel(model).Prefix;

    public static string ProviderName(string model)
    {
        switch (ProviderOf(model))
        {
            case "gemini": return "Gemini";
            case "anthropic": return "Claude";
            case "openai": return "OpenAI";
            case null: return "AI";
            default: return ProviderOf(model);
        }
    }

    public static bool IsGatewayModel(string model)
    {
        var (prefix, bare) = SplitModel(model);
        return !string.IsNullOrEmpty(prefix) && !string.IsNullOrEmpty(bare);
    }

    public static string ModelOf(AiService.ModelSpec spec)
    {
        var model = Trimmed(spec?.Model);
        if (model == null)
            throw AiAlerts.Mark(new BusinessException(Texts.Format(App.Translations.AI.ModelEmpty, spec?.Source ?? "?")), AiFaultKind.ModelNotFound);
        if (!IsGatewayModel(model))
            throw AiAlerts.Mark(new BusinessException(Texts.Format(App.Translations.AI.ModelNoPrefix, spec?.Source ?? "?", model)), AiFaultKind.ModelNotFound);
        return model;
    }

    public sealed class ContentPart
    {
        public string Type;
        public string Text;
        public byte[] Data;
        public string Format;
        public string MimeType;
        public string FileName;

        public static ContentPart FromText(string text) => new ContentPart { Type = "text", Text = text ?? "" };

        public static ContentPart InputAudio(byte[] bytes, string format) =>
            new ContentPart { Type = "input_audio", Data = bytes, Format = format };

        public static ContentPart File(byte[] bytes, string mimeType, string fileName = null) =>
            new ContentPart { Type = "file", Data = bytes, MimeType = mimeType, FileName = fileName };
    }

    public sealed class ChatRequest
    {
        public string Model;
        public string SystemPrompt;
        public IReadOnlyList<ContentPart> UserContent;
        public int MaxTokens;
        public double? Temperature;
        public string ReasoningEffort;
        public string[] Tags;

        public bool ThrowOnTruncation = true;

        public int MinUsableChars;

        public bool LowEffortOnRetry;
        public TimeSpan? Timeout;

        public bool RetryLongFailure = true;

        public IReadOnlyList<JsonElement> History;

        public IReadOnlyList<JsonElement> Tools;

        public string ToolChoice;
    }

    public sealed class ToolCall
    {
        public string Id;
        public string Name;
        public string Arguments;
    }

    public sealed class ChatResult
    {
        public string Text = "";
        public string Refusal = "";
        public string FinishReason;
        public string Model;
        public int? InputTokens;
        public int? OutputTokens;
        public int? ReasoningTokens;
        public decimal? Cost;
        public string GatewayCallId;
        public long HttpMs;
        public int Attempts = 1;
        public string EffectiveEffort;

        public List<ToolCall> ToolCalls = new List<ToolCall>();

        public JsonElement? AssistantMessage;
    }

    public static bool IsRefusal(ChatResult r) =>
        r != null && (ClassifyFinish(r.FinishReason, r.Text) == FinishOutcome.Refused
                      || (r.Text.Length == 0 && r.Refusal.Length > 0));

    internal const int DefaultMaxTokens = 100000;

    internal const int MaxTokensCeiling = 128000;
    internal const int MinTokens = 16;

    internal static readonly TimeSpan ChatTimeout = TimeSpan.FromSeconds(900);

    public static readonly TimeSpan AudioTimeout = TimeSpan.FromMinutes(15);

    public static TimeSpan AudioTimeoutFor(double audioSeconds) =>
        audioSeconds <= 0
            ? AudioTimeout
            : TimeSpan.FromSeconds(Math.Min(AudioTimeout.TotalSeconds, Math.Max(180, 120 + audioSeconds / 10)));

    private static readonly HttpClient Http = new HttpClient(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45),
        TimeSpan.FromSeconds(120),
    };

    private const long LongFailureMs = 60_000;

    internal static bool IsTransient(AiGatewayErrorKind kind) =>
        kind == AiGatewayErrorKind.Network
        || kind == AiGatewayErrorKind.Timeout
        || kind == AiGatewayErrorKind.Server
        || kind == AiGatewayErrorKind.RateLimit
        || kind == AiGatewayErrorKind.EmptyResponse;

    private static bool IsSuccess(HttpStatusCode status) => (int)status >= 200 && (int)status < 300;

    private sealed class RawResponse
    {
        public HttpStatusCode Status;
        public string Body = "";
        public long ElapsedMs;
        public decimal? Cost;
        public string CallId;
        public double? RetryAfterSeconds;
    }

    private static async Task<RawResponse> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await Http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            sw.Stop();
            return new RawResponse
            {
                Status = response.StatusCode,
                Body = body ?? "",
                ElapsedMs = sw.ElapsedMilliseconds,
                Cost = ParseCost(Header(response, "x-litellm-response-cost")),
                CallId = Header(response, "x-litellm-call-id"),
                RetryAfterSeconds = ParseRetryAfter(Header(response, "retry-after")),
            };
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            var message = $"AI gateway request timed out after {timeout.TotalSeconds:0} s ({request.RequestUri}).";
            LogError(message);
            throw new AiGatewayException(message, ex) { Kind = AiGatewayErrorKind.Timeout, ElapsedMs = sw.ElapsedMilliseconds };
        }
        catch (HttpRequestException ex)
        {

            var message = $"AI gateway HTTP request failed (network/DNS/TLS) at {request.RequestUri}: {ex.Message}";
            LogError(message);
            throw new AiGatewayException(message, ex) { Kind = AiGatewayErrorKind.Network, ElapsedMs = sw.ElapsedMilliseconds };
        }
    }

    private static string Header(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
            return values.FirstOrDefault();
        if (response.Content != null && response.Content.Headers.TryGetValues(name, out var contentValues))
            return contentValues.FirstOrDefault();
        return null;
    }

    public sealed class PassThroughResult
    {
        public HttpStatusCode Status;
        public string Body = "";
        public long ElapsedMs;
        public string CallId;
        public decimal? Cost;
        public bool Success => IsSuccess(Status);
    }

    public static PassThroughResult PostPassThrough(string route, string json, string[] tags, TimeSpan timeout)
    {
        var url = RequireBaseUrl() + "/" + (route ?? "").TrimStart('/');
        var key = RequireKey();
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json ?? "", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (tags != null && tags.Length > 0)
            request.Headers.TryAddWithoutValidation("x-litellm-tags", string.Join(",", tags));

        var raw = SendAsync(request, timeout, CancellationToken.None).GetAwaiter().GetResult();
        return new PassThroughResult { Status = raw.Status, Body = raw.Body, ElapsedMs = raw.ElapsedMs, CallId = raw.CallId, Cost = raw.Cost };
    }

    public sealed class SpeechRequest
    {
        public string Model;
        public Func<byte[]> Audio;
        public string MimeType;
        public string[] Languages;
        public string[] Vocabulary;
        public string[] Tags;
        public TimeSpan Timeout;
    }

    public sealed class SpeechWord
    {
        public double Start;
        public double End;
        public string Text;
        public string Speaker;
    }

    public sealed class SpeechResult
    {
        public List<SpeechWord> Words = new List<SpeechWord>();

        public string Status;
        public int? InputTokens;
        public int? OutputTokens;
        public decimal? Cost;
        public string GatewayCallId;

        public AiGatewayException Refused;
    }

    internal static Func<SpeechRequest, SpeechResult> SpeechOverride = null;

    public static List<SpeechResult> TranscribeSpeech(IReadOnlyList<SpeechRequest> requests, int parallel)
    {
        if (SpeechOverride != null)
            return requests.Select(SpeechOverride).ToList();

        var url = RequireBaseUrl() + "/v1beta/interactions";
        var key = RequireKey();
        return SpeechAllAsync(url, key, requests, parallel).GetAwaiter().GetResult();
    }

    private static async Task<List<SpeechResult>> SpeechAllAsync(string url, string key, IReadOnlyList<SpeechRequest> requests, int parallel)
    {
        using var stop = new CancellationTokenSource();
        using var slots = new SemaphoreSlim(Math.Max(1, parallel));

        async Task<SpeechResult> One(SpeechRequest request)
        {
            await slots.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                return await SpeechAsync(url, key, request, stop.Token).ConfigureAwait(false);
            }
            catch (AiGatewayException)
            {
                stop.Cancel();
                throw;
            }
            finally
            {
                slots.Release();
            }
        }

        var tasks = requests.Select(One).ToList();
        try
        {
            return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
        }
        catch (Exception)
        {

            var first = tasks.Where(t => t.IsFaulted).Select(t => t.Exception?.InnerException).OfType<AiGatewayException>().FirstOrDefault();
            if (first != null)
                throw first;
            throw;
        }
    }

    private static async Task<SpeechResult> SpeechAsync(string url, string key, SpeechRequest req, CancellationToken ct)
    {
        var json = SerializePayload(BuildSpeechPayload(req));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var tags = TagHeader(req.Tags);
                if (tags != null)
                    request.Headers.TryAddWithoutValidation("x-litellm-tags", tags);

                var raw = await SendAsync(request, req.Timeout, ct).ConfigureAwait(false);
                if (!IsSuccess(raw.Status))
                    throw ErrorFrom(raw, "speech", req.Model);

                SpeechResult result;
                try
                {
                    result = ParseSpeech(raw.Body);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    throw new AiGatewayException($"AI gateway speech response has an unexpected shape (model={req.Model}): {ex.Message}", ex)
                    {
                        Kind = AiGatewayErrorKind.Parse,
                        StatusCode = raw.Status,
                        Model = req.Model,
                    };
                }
                if (result.Words.Count == 0 && result.Status != "completed")
                    throw new AiGatewayException($"The speech model returned no words (status={result.Status ?? "n/a"}, model={req.Model}).")
                    {
                        Kind = AiGatewayErrorKind.EmptyResponse,
                        StatusCode = raw.Status,
                        Model = req.Model,
                    };
                result.Cost = raw.Cost;
                result.GatewayCallId = raw.CallId;
                return result;
            }
            catch (AiGatewayException ex) when (ex.Kind == AiGatewayErrorKind.ContentFiltered)
            {
                return new SpeechResult { Status = "refused", Refused = ex };
            }
            catch (AiGatewayException ex) when (attempt <= RetryDelays.Length && IsTransient(ex.Kind))
            {
                var delay = RetryDelays[attempt - 1];
                if (ex.RetryAfterSeconds.HasValue && ex.RetryAfterSeconds.Value > delay.TotalSeconds)
                    delay = TimeSpan.FromSeconds(Math.Min(ex.RetryAfterSeconds.Value, 120));
                LogWarning($"AiGateway speech attempt {attempt}/{RetryDelays.Length + 1} failed ({ex.Kind}, model={req.Model}); "
                    + $"retrying in {delay.TotalSeconds:0}s.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    internal static Dictionary<string, object> BuildSpeechPayload(SpeechRequest req)
    {
        var config = new Dictionary<string, object>
        {
            ["mode"] = new Dictionary<string, object>
            {
                ["type"] = "verbatim",
                ["diarization_mode"] = "speaker",
                ["timestamp_granularities"] = new[] { "word" },
            },
        };
        if (req.Languages != null && req.Languages.Length > 0)
            config["language_codes"] = req.Languages;
        if (req.Vocabulary != null && req.Vocabulary.Length > 0)
            config["custom_vocabulary"] = req.Vocabulary;
        return new Dictionary<string, object>
        {
            ["model"] = req.Model,

            ["store"] = false,
            ["input"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["type"] = "audio",
                    ["mime_type"] = req.MimeType,
                    ["data"] = Convert.ToBase64String(req.Audio() ?? Array.Empty<byte>()),
                },
            },
            ["generation_config"] = new Dictionary<string, object> { ["transcription_config"] = config },
        };
    }

    internal static SpeechResult ParseSpeech(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var result = new SpeechResult { Status = GetString(root, "status") };
        foreach (var step in Items(root, "steps"))
            foreach (var content in Items(step, "content"))
                foreach (var a in Items(content, "annotations"))
                    if (GetString(a, "type") == "word_info")
                        result.Words.Add(new SpeechWord
                        {
                            Text = GetString(a, "text"),
                            Speaker = GetString(a, "speaker"),
                            Start = Offset(GetString(a, "start_offset")),
                            End = Offset(GetString(a, "end_offset")),
                        });
        if (root.TryGetProperty("usage", out var usage))
        {
            result.InputTokens = GetInt(usage, "total_input_tokens");
            result.OutputTokens = GetInt(usage, "total_output_tokens");
        }
        return result;
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
            : Enumerable.Empty<JsonElement>();

    private static double Offset(string value) =>
        double.TryParse((value ?? "").TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;

    internal static decimal? ParseCost(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;
        if (!decimal.TryParse(header.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost))
            return null;
        return cost > 0 ? cost : (decimal?)null;
    }

    private static double? ParseRetryAfter(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;
        return double.TryParse(header.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : (double?)null;
    }

    public static async Task<ChatResult> ChatAsync(ChatRequest req, CancellationToken ct = default)
    {
        if (req == null)
            throw new ArgumentNullException(nameof(req));
        if (string.IsNullOrWhiteSpace(req.Model))
            throw new ArgumentException("The gateway model is empty.", nameof(req));

        var key = RequireKey();
        var prefix = SplitModel(req.Model).Prefix;
        var maxTokens = ClampMaxTokens(req.MaxTokens, req.Model);
        var temperature = EffectiveTemperature(prefix, req.Temperature, req.Model);
        var effort = req.ReasoningEffort;
        var sendStore = prefix == "openai";
        var loweredOnce = false;
        var longFailures = 0;

        for (var attempt = 1; ; attempt++)
        {

            var stats = AiService.CurrentCall.Value;
            if (stats != null) stats.Attempts = attempt;

            var attemptEffort = req.LowEffortOnRetry && attempt > 1 ? "low" : effort;
            if (req.LowEffortOnRetry && attempt > 1 && attemptEffort != effort)
                LogWarning($"AiGateway: attempt {attempt} runs with reasoning_effort=low (model={req.Model}).");

            try
            {
                var result = await OnceAsync(key, req, maxTokens, attemptEffort, temperature, sendStore, ct).ConfigureAwait(false);
                result.Attempts = attempt;
                return result;
            }
            catch (AiGatewayException ex) when (ex.Kind == AiGatewayErrorKind.UnsupportedParameter)
            {

                var which = DroppableParameter(ex);
                if (which == "temperature" && temperature.HasValue)
                {
                    LogWarning($"AiGateway: {req.Model} rejected 'temperature' - resending without it.");
                    temperature = null;
                    continue;
                }
                if (which == "store" && sendStore)
                {
                    LogWarning($"AiGateway: {req.Model} rejected 'store' - resending without it.");
                    sendStore = false;
                    continue;
                }
                if (which == "reasoning" && effort != null)
                {
                    LogWarning($"AiGateway: {req.Model} rejected reasoning_effort='{effort}' - resending with the model default.");
                    effort = null;
                    continue;
                }
                throw;
            }
            catch (AiGatewayException ex) when (ex.Kind == AiGatewayErrorKind.Truncated && req.ThrowOnTruncation
                                                 && !loweredOnce && CanLowerEffort(attemptEffort))
            {

                LogWarning($"AiGateway: answer cut off at max_tokens={maxTokens} with reasoning_effort={attemptEffort ?? "default"} "
                    + $"- retrying once with reasoning_effort=low (model={req.Model}).");
                effort = "low";
                loweredOnce = true;
            }
            catch (AiGatewayException ex) when (attempt <= RetryDelays.Length && IsTransient(ex.Kind))
            {
                if ((ex.Kind == AiGatewayErrorKind.Server || ex.Kind == AiGatewayErrorKind.Timeout) && ex.ElapsedMs > LongFailureMs
                    && (!req.RetryLongFailure || ++longFailures > 1))
                    throw;

                var delay = RetryDelays[attempt - 1];
                if (ex.RetryAfterSeconds.HasValue && ex.RetryAfterSeconds.Value > delay.TotalSeconds)
                    delay = TimeSpan.FromSeconds(Math.Min(ex.RetryAfterSeconds.Value, 120));
                LogWarning($"AiGateway attempt {attempt}/{RetryDelays.Length + 1} failed ({ex.Kind}, model={req.Model}); "
                    + $"retrying in {delay.TotalSeconds:0}s.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static readonly JsonSerializerOptions PayloadJson = new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string SerializePayload(Dictionary<string, object> payload) => JsonSerializer.Serialize(payload, PayloadJson);

    internal const int StreamedBinaryThreshold = 256 * 1024;

    internal const string BinaryPlaceholder = "__JV_BINARY_{0}__";

    private const int Base64ChunkBytes = 49152;

    internal static void WriteJsonWithBinaries(System.IO.Stream output, string json, IReadOnlyList<byte[]> binaries)
    {
        var pos = 0;
        var buffer = new byte[Base64ChunkBytes / 3 * 4];
        for (var i = 0; i < binaries.Count; i++)
        {
            var marker = string.Format(CultureInfo.InvariantCulture, BinaryPlaceholder, i);
            var at = json.IndexOf(marker, pos, StringComparison.Ordinal);
            if (at < 0)
                throw new InvalidOperationException($"The request has no place for binary part {i}.");
            WriteUtf8(output, json, pos, at - pos);

            var data = binaries[i] ?? Array.Empty<byte>();
            for (var offset = 0; offset < data.Length; offset += Base64ChunkBytes)
            {
                var length = Math.Min(Base64ChunkBytes, data.Length - offset);
                var status = System.Buffers.Text.Base64.EncodeToUtf8(new ReadOnlySpan<byte>(data, offset, length), buffer,
                    out _, out var written, isFinalBlock: offset + length >= data.Length);
                if (status != System.Buffers.OperationStatus.Done)
                    throw new InvalidOperationException($"Base64 encoding of binary part {i} stopped with {status}.");
                output.Write(buffer, 0, written);
            }
            pos = at + marker.Length;
        }
        WriteUtf8(output, json, pos, json.Length - pos);
    }

    private static void WriteUtf8(System.IO.Stream output, string text, int start, int length)
    {
        if (length <= 0)
            return;
        var bytes = Encoding.UTF8.GetBytes(text.Substring(start, length));
        output.Write(bytes, 0, bytes.Length);
    }

    private static HttpContent StreamedJsonContent(string json, IReadOnlyList<byte[]> binaries)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"jv-ai-request-{Guid.NewGuid():N}.json");
        var file = new System.IO.FileStream(path, System.IO.FileMode.CreateNew, System.IO.FileAccess.ReadWrite,
            System.IO.FileShare.None, 81920, System.IO.FileOptions.DeleteOnClose);
        try
        {
            WriteJsonWithBinaries(file, json, binaries);
            file.Flush();
            file.Position = 0;
            var content = new StreamContent(file, 81920);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            content.Headers.ContentLength = file.Length;
            return content;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal static string MemoryNote()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            using var process = Process.GetCurrentProcess();
            return $"process {process.WorkingSet64 / (1024 * 1024)} MB, managed heap {GC.GetTotalMemory(false) / (1024 * 1024)} MB, "
                + $"limit {info.TotalAvailableMemoryBytes / (1024 * 1024)} MB";
        }
        catch (Exception)
        {
            return "memory unknown";
        }
    }

    private static async Task<ChatResult> OnceAsync(string key, ChatRequest req, int maxTokens, string effort,
        double? temperature, bool sendStore, CancellationToken ct)
    {
        var streamed = new List<byte[]>();
        var json = SerializePayload(BuildPayload(req, maxTokens, effort, temperature, sendStore, streamed));

        using var request = new HttpRequestMessage(HttpMethod.Post, RequireBaseUrl() + "/v1/chat/completions")
        {
            Content = streamed.Count == 0
                ? new StringContent(json, Encoding.UTF8, "application/json")
                : StreamedJsonContent(json, streamed),
        };
        if (streamed.Count > 0)
            LogDebug($"AiGateway: request with {streamed.Count} streamed binary part(s), {streamed.Sum(b => (long)b.Length)} bytes "
                + $"(model={req.Model}); {MemoryNote()}.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var tags = TagHeader(req.Tags);
        if (tags != null)
            request.Headers.TryAddWithoutValidation("x-litellm-tags", tags);

        var raw = await SendAsync(request, req.Timeout ?? ChatTimeout, ct).ConfigureAwait(false);
        if (!IsSuccess(raw.Status))
            throw ErrorFrom(raw, "chat", req.Model);

        ParsedChat r;
        try
        {
            r = ParseResponse(raw.Body);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or KeyNotFoundException or IndexOutOfRangeException)
        {
            var message = $"AI gateway response JSON has an unexpected shape (model={req.Model}); body={Snippet(raw.Body)}; error={ex.Message}";
            LogError(message);
            throw new AiGatewayException(message, ex)
            {
                Kind = AiGatewayErrorKind.Parse,
                StatusCode = raw.Status,
                Model = req.Model,
                ResponseBodySnippet = Snippet(raw.Body),
            };
        }

        if (r.Error != null && !r.HasChoices)
            throw ErrorFrom(raw, "chat", req.Model, r.Error);

        var result = new ChatResult
        {
            Text = r.Text,
            Refusal = r.Refusal,
            FinishReason = r.FinishReason,
            Model = req.Model,
            InputTokens = r.InputTokens,
            OutputTokens = r.OutputTokens,
            ReasoningTokens = r.ReasoningTokens,
            Cost = raw.Cost,
            GatewayCallId = raw.CallId,
            HttpMs = raw.ElapsedMs,
            EffectiveEffort = effort,
            ToolCalls = r.ToolCalls,
            AssistantMessage = r.AssistantMessage,
        };
        FillStats(result);

        LogDebug($"[AI] gateway model={req.Model} finish={r.FinishReason ?? "n/a"} in={Fmt(r.InputTokens)} out={Fmt(r.OutputTokens)} "
            + $"reasoning={Fmt(r.ReasoningTokens)} cost={(raw.Cost.HasValue ? raw.Cost.Value.ToString(CultureInfo.InvariantCulture) : "n/a")} "
            + $"chars={r.Text.Length} effort={effort ?? "default"} httpMs={raw.ElapsedMs} callId={raw.CallId ?? "n/a"}"
            + (req.Tools != null && req.Tools.Count > 0 ? $" tools={req.Tools.Count} toolCalls={r.ToolCalls.Count}" : ""));

        if (!r.HasChoices)
            throw new AiGatewayException($"AI gateway returned no choices (model={req.Model}); body={Snippet(raw.Body)}")
            {
                Kind = AiGatewayErrorKind.EmptyResponse,
                StatusCode = raw.Status,
                Model = req.Model,
                ResponseBodySnippet = Snippet(raw.Body),
            };

        switch (ClassifyFinish(r.FinishReason, r.Text, r.ToolCalls.Count > 0))
        {
            case FinishOutcome.ToolCalls:

                return result;

            case FinishOutcome.Completed:
                if (req.MinUsableChars > 0 && r.Text.Trim().Length < req.MinUsableChars)
                    throw new AiGatewayException(
                        Texts.Format(App.Translations.AI.AnswerUnusable, r.FinishReason ?? "n/a", r.Text.Length, req.Model))
                    {
                        Kind = AiGatewayErrorKind.EmptyResponse,
                        StatusCode = raw.Status,
                        Model = req.Model,
                    };

                if (r.ReasoningTokens.HasValue && r.ReasoningTokens.Value > maxTokens / 2)
                    LogWarning($"AiGateway: {r.ReasoningTokens.Value} of the {maxTokens} token ceiling went on thinking, "
                        + $"the answer is {Fmt(r.OutputTokens)} tokens (model={req.Model}, reasoning_effort={effort ?? "default"}). "
                        + "Pin the AI Model's Thinking and MaxTokens for this call site.");
                return result;

            case FinishOutcome.Truncated:
                if (!req.ThrowOnTruncation)
                    return result;

                throw new AiGatewayException(
                    Texts.Format(App.Translations.AI.AnswerTruncated, maxTokens, Fmt(r.OutputTokens), Fmt(r.ReasoningTokens), r.Text.Length, req.Model, effort ?? "default"))
                {
                    Kind = AiGatewayErrorKind.Truncated,
                    StatusCode = raw.Status,
                    Model = req.Model,
                };

            case FinishOutcome.Refused:

                LogWarning($"AiGateway: the model refused (finish_reason={r.FinishReason ?? "n/a"}, model={req.Model}); "
                    + $"body={Snippet(raw.Body, 600)}");
                return result;

            default:
                throw new AiGatewayException(
                    Texts.Format(App.Translations.AI.AnswerNone, r.FinishReason ?? "n/a", req.Model))
                {
                    Kind = AiGatewayErrorKind.EmptyResponse,
                    StatusCode = raw.Status,
                    Model = req.Model,
                    ResponseBodySnippet = Snippet(raw.Body),
                };
        }
    }

    private static void FillStats(ChatResult r)
    {
        var stats = AiService.CurrentCall.Value;
        if (stats == null)
            return;
        var (prefix, _) = SplitModel(r.Model);
        stats.Model = r.Model;
        stats.Provider = prefix;
        stats.HttpMs = r.HttpMs;
        stats.InputTokens = r.InputTokens;
        stats.OutputTokens = r.OutputTokens;
        stats.ReasoningTokens = r.ReasoningTokens;
        stats.FinishReason = r.FinishReason;
        stats.EffectiveThinking = r.EffectiveEffort;
        stats.Cost = r.Cost;
        stats.GatewayCallId = r.GatewayCallId;
    }

    public static async Task<string> GenerateAsync(AiService.ModelSpec spec, string systemPrompt, string inputData,
        CancellationToken ct = default)
    {
        var model = ModelOf(spec);

        var input = string.IsNullOrWhiteSpace(inputData) ? "(no input)" : inputData;

        var request = new ChatRequest
        {
            Model = model,
            SystemPrompt = systemPrompt,
            UserContent = new[] { ContentPart.FromText(input) },
            MaxTokens = spec?.MaxTokens ?? 0,
            Temperature = spec?.Temperature,
            ReasoningEffort = spec?.Thinking,
            Tags = Tags(spec?.Source, model),
            ThrowOnTruncation = true,
        };

        var result = await ChatAsync(request, ct).ConfigureAwait(false);

        if (IsRefusal(result))
            throw new BusinessException(
                Texts.Format(App.Translations.AI.ModelDeclined, result.FinishReason ?? "n/a", model + (result.Refusal.Length > 0 ? $", refusal: {Snippet(result.Refusal, 300)}" : "")));

        return result.Text;
    }

    internal static Dictionary<string, object> BuildPayload(ChatRequest req, int maxTokens, string effort,
        double? temperature, bool sendStore, List<byte[]> streamed = null)
    {
        var messages = new List<object>();
        if (!string.IsNullOrEmpty(req.SystemPrompt))
            messages.Add(new Dictionary<string, object> { ["role"] = "system", ["content"] = req.SystemPrompt });
        messages.Add(new Dictionary<string, object> { ["role"] = "user", ["content"] = UserContent(req.UserContent, streamed) });

        if (req.History != null)
            foreach (var turn in req.History)
                messages.Add(turn);

        var payload = new Dictionary<string, object>
        {
            ["model"] = req.Model,
            ["messages"] = messages,
            ["max_tokens"] = maxTokens,
            ["stream"] = false,

            ["drop_params"] = true,
        };
        if (req.Tools != null && req.Tools.Count > 0)
            payload["tools"] = req.Tools;
        if (!string.IsNullOrEmpty(req.ToolChoice))
            payload["tool_choice"] = req.ToolChoice;
        if (temperature.HasValue)
            payload["temperature"] = temperature.Value;
        if (!string.IsNullOrWhiteSpace(effort))
            payload["reasoning_effort"] = effort;

        if (sendStore)
            payload["store"] = false;
        return payload;
    }

    private static object UserContent(IReadOnlyList<ContentPart> parts, List<byte[]> streamed = null)
    {
        if (parts == null || parts.Count == 0)
            return "";
        if (parts.Count == 1 && parts[0].Type == "text")
            return parts[0].Text ?? "";

        string Base64Of(byte[] data)
        {
            data ??= Array.Empty<byte>();
            if (streamed == null || data.Length < StreamedBinaryThreshold)
                return Convert.ToBase64String(data);
            streamed.Add(data);
            return string.Format(CultureInfo.InvariantCulture, BinaryPlaceholder, streamed.Count - 1);
        }

        var list = new List<object>(parts.Count);
        foreach (var part in parts)
        {
            switch (part.Type)
            {
                case "input_audio":
                    list.Add(new Dictionary<string, object>
                    {
                        ["type"] = "input_audio",
                        ["input_audio"] = new Dictionary<string, object>
                        {
                            ["data"] = Base64Of(part.Data),
                            ["format"] = string.IsNullOrWhiteSpace(part.Format) ? "mp3" : part.Format,
                        },
                    });
                    break;
                case "file":
                    var file = new Dictionary<string, object>
                    {
                        ["file_data"] = "data:" + (string.IsNullOrWhiteSpace(part.MimeType) ? "application/octet-stream" : part.MimeType)
                            + ";base64," + Base64Of(part.Data),
                    };
                    if (!string.IsNullOrWhiteSpace(part.FileName))
                        file["filename"] = part.FileName;
                    list.Add(new Dictionary<string, object> { ["type"] = "file", ["file"] = file });
                    break;
                default:
                    list.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = part.Text ?? "" });
                    break;
            }
        }
        return list;
    }

    internal static int ClampMaxTokens(int maxTokens, string model)
    {
        if (maxTokens <= 0)
            return DefaultMaxTokens;
        if (maxTokens > MaxTokensCeiling)
        {
            LogWarning($"AiGateway: MaxTokens {maxTokens} is above the ceiling of {MaxTokensCeiling}, using the ceiling (model={model}).");
            return MaxTokensCeiling;
        }
        if (maxTokens < MinTokens)
        {
            LogWarning($"AiGateway: MaxTokens {maxTokens} is below the minimum of {MinTokens}, using the minimum (model={model}).");
            return MinTokens;
        }
        return maxTokens;
    }

    internal static double? EffectiveTemperature(string prefix, double? temperature, string model)
    {
        if (prefix == "gemini")
            return temperature ?? 0.2;
        if (prefix == "anthropic" && temperature.HasValue && temperature.Value > 1)
        {
            LogWarning($"AiGateway: temperature {temperature.Value.ToString(CultureInfo.InvariantCulture)} is above Anthropic's ceiling of 1, using 1 (model={model}).");
            return 1;
        }
        return temperature;
    }

    internal static bool CanLowerEffort(string effort) =>
        effort == null || effort == "medium" || effort == "high" || effort == "xhigh" || effort == "max";

    public static string[] Tags(string source, string routedModel, string operation = null)
    {
        var tags = new List<string> { "app:aicrm" };
        string tenantCode = null;
        try { tenantCode = TenantConfig.TenantCodeOf(AiCostLedger.CurrentTenantId ?? TenantConfig.AmbientTenantId()); } catch (Exception) { }
        if (!string.IsNullOrWhiteSpace(tenantCode)) tags.Add("tenant:" + SanitizeTag(tenantCode));
        var prefix = SplitModel(routedModel).Prefix;
        if (prefix != null) tags.Add("provider:" + prefix);
        if (!string.IsNullOrWhiteSpace(source)) tags.Add("source:" + SanitizeTag(source));
        if (!string.IsNullOrWhiteSpace(operation)) tags.Add("op:" + SanitizeTag(operation));
        string context = null;
        try { context = AiAlerts.Context; } catch (Exception) { }
        if (!string.IsNullOrWhiteSpace(context)) tags.Add("ctx:" + SanitizeTag(context));
        return tags.ToArray();
    }

    private static string TagHeader(string[] tags) =>
        tags == null || tags.Length == 0 ? null : string.Join(",", tags.Where(t => !string.IsNullOrWhiteSpace(t)));

    internal static string SanitizeTag(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                     || c == '-' || c == '_' || c == '.' || c == ':' || c == '/';
            sb.Append(ok ? c : '-');
        }
        var s = Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
        return s.Length <= 60 ? s : s.Substring(0, 60);
    }

    internal sealed class ParsedChat
    {
        public bool HasChoices;
        public string Text = "";
        public string Refusal = "";
        public string FinishReason;
        public int? InputTokens;
        public int? OutputTokens;
        public int? ReasoningTokens;
        public ParsedError Error;
        public List<ToolCall> ToolCalls = new List<ToolCall>();
        public JsonElement? AssistantMessage;
    }

    internal static ParsedChat ParseResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var r = new ParsedChat();

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            r.Error = ErrorFromElement(err);

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            r.HasChoices = true;
            var choice = choices[0];
            r.FinishReason = GetString(choice, "finish_reason");
            if (choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                if (message.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String)
                        r.Text = content.GetString() ?? "";
                    else if (content.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in content.EnumerateArray())
                            if (GetString(part, "type") == "text")
                                sb.Append(GetString(part, "text"));
                        r.Text = sb.ToString();
                    }
                }
                r.Refusal = GetString(message, "refusal") ?? "";

                if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (var call in calls.EnumerateArray())
                    {
                        if (call.ValueKind != JsonValueKind.Object) continue;
                        var fn = call.TryGetProperty("function", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
                        string args = null;
                        if (fn.ValueKind == JsonValueKind.Object && fn.TryGetProperty("arguments", out var a))
                            args = a.ValueKind == JsonValueKind.String ? a.GetString() : a.GetRawText();
                        r.ToolCalls.Add(new ToolCall
                        {
                            Id = GetString(call, "id"),
                            Name = fn.ValueKind == JsonValueKind.Object ? GetString(fn, "name") : null,
                            Arguments = string.IsNullOrWhiteSpace(args) ? "{}" : args,
                        });
                    }

                r.AssistantMessage = message.Clone();
            }
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            r.InputTokens = GetInt(usage, "prompt_tokens");
            r.OutputTokens = GetInt(usage, "completion_tokens");
            if (usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
                r.ReasoningTokens = GetInt(details, "reasoning_tokens");
        }

        return r;
    }

    internal enum FinishOutcome { Completed, Truncated, Refused, Empty, ToolCalls }

    internal static FinishOutcome ClassifyFinish(string finishReason, string text, bool hasToolCalls = false)
    {
        var f = (finishReason ?? "").Trim().ToLowerInvariant();
        switch (f)
        {
            case "tool_calls":
            case "function_call":
            case "tool_use":
                return FinishOutcome.ToolCalls;
        }
        if (hasToolCalls && f != "length" && f != "max_tokens" && f != "max_output_tokens")
            return FinishOutcome.ToolCalls;
        switch (f)
        {
            case "":
            case "stop":
            case "end_turn":
            case "stop_sequence":
                return FinishOutcome.Completed;
            case "length":
            case "max_tokens":
            case "max_output_tokens":
                return FinishOutcome.Truncated;
            case "content_filter":
            case "refusal":
            case "safety":
            case "recitation":
            case "prohibited_content":
            case "blocklist":
            case "spii":
                return FinishOutcome.Refused;
        }
        if (string.IsNullOrEmpty(text))
            return FinishOutcome.Empty;
        LogWarning($"AiGateway: unknown finish_reason '{finishReason}' with {text.Length} chars of text - accepted.");
        return FinishOutcome.Completed;
    }

    internal sealed class ParsedError
    {
        public string Type;
        public string Code;
        public string Message;
        public string Param;
    }

    internal static ParsedError TryParseError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object)
                    return ErrorFromElement(err);
                if (err.ValueKind == JsonValueKind.String)
                    return new ParsedError { Message = err.GetString() };
            }
            if (root.TryGetProperty("detail", out var detail))
                return new ParsedError { Message = detail.ValueKind == JsonValueKind.String ? detail.GetString() : detail.GetRawText() };
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ParsedError ErrorFromElement(JsonElement err) => new ParsedError
    {
        Type = GetString(err, "type"),
        Code = err.TryGetProperty("code", out var code)
            ? (code.ValueKind == JsonValueKind.String ? code.GetString()
               : code.ValueKind == JsonValueKind.Number ? code.GetRawText() : null)
            : null,
        Message = GetString(err, "message"),
        Param = GetString(err, "param"),
    };

    internal static AiGatewayErrorKind ClassifyError(HttpStatusCode status, ParsedError err)
    {
        var s = (int)status;
        var text = ((err?.Message ?? "") + " " + (err?.Type ?? "") + " " + (err?.Code ?? "")).ToLowerInvariant();
        var param = (err?.Param ?? "").ToLowerInvariant();

        if (Any(text, "insufficient_quota", "credit balance", "credit_balance", "billing", "spend_limit_exceeded",
                "usage_limit_exceeded", "budget has been exceeded", "exceededbudget", "budget_exceeded",
                "exceeded your current quota", "payment required")
            || s == 402)
            return AiGatewayErrorKind.Quota;

        if (s == 401 || Any(text, "token_not_found_in_db", "invalid proxy server token", "invalid_api_key",
                "incorrect api key", "authenticationerror", "authentication error", "invalid x-api-key", "api key not valid"))
            return AiGatewayErrorKind.Auth;

        if (s == 403 || Any(text, "team_model_access_denied", "team not allowed to access model",
                "key not allowed to access model", "permission_denied", "permissiondeniederror"))
            return AiGatewayErrorKind.Permission;

        if (s == 404 || Any(text, "notfounderror", "model_not_found", "no healthy deployments", "invalid model name",
                "not a valid model", "llm provider not provided", "is not found"))
            return AiGatewayErrorKind.ModelNotFound;

        if (s == 429 || Any(text, "ratelimiterror", "rate_limit", "rate limit", "slow_down", "resource_exhausted"))
            return AiGatewayErrorKind.RateLimit;

        if (s == 413 || Any(text, "context_length_exceeded", "contextwindowexceeded", "maximum context length",
                "prompt is too long", "request entity too large", "request_too_large"))
            return AiGatewayErrorKind.RequestTooLarge;

        if (Any(text, "contentpolicyviolation", "content_policy", "content policy"))
            return AiGatewayErrorKind.ContentFiltered;

        if (Any(text, "unsupportedparamserror", "unsupported_parameter", "unsupported_value", "unsupported parameter",
                "unsupported value", "does not support parameters", "does not support temperature",
                "doesn't support temperature"))
            return AiGatewayErrorKind.UnsupportedParameter;

        if (s == 408 || s == 524 || Any(text, "timeout error", "apitimeouterror"))
            return AiGatewayErrorKind.Timeout;

        if (s >= 500 || Any(text, "internalservererror", "serviceunavailable", "server_error", "overloaded",
                "badgateway", "gatewaytimeout", "apiconnectionerror"))
            return AiGatewayErrorKind.Server;

        if (s == 400)
            return AiGatewayErrorKind.BadRequest;

        return AiGatewayErrorKind.Http;
    }

    private static bool Any(string haystack, params string[] needles) =>
        needles.Any(n => haystack.IndexOf(n, StringComparison.Ordinal) >= 0);

    internal static string DroppableParameter(AiGatewayException ex)
    {
        var param = (ex?.ErrorParam ?? "").Trim().ToLowerInvariant();
        if (param.StartsWith("temperature", StringComparison.Ordinal)) return "temperature";
        if (param.StartsWith("store", StringComparison.Ordinal)) return "store";
        if (param.StartsWith("reasoning", StringComparison.Ordinal) || param.StartsWith("thinking", StringComparison.Ordinal)) return "reasoning";

        var text = (ex?.Message ?? "").ToLowerInvariant();
        if (text.Contains("temperature")) return "temperature";
        if (text.Contains("'store'") || text.Contains("\"store\"")) return "store";
        if (text.Contains("reasoning") || text.Contains("thinking")) return "reasoning";
        return null;
    }

    private static AiGatewayException ErrorFrom(RawResponse raw, string what, string model, ParsedError parsed = null)
    {
        var err = parsed ?? TryParseError(raw.Body);
        var kind = ClassifyError(raw.Status, err);

        var message =
            $"AI gateway error ({what}): {(int)raw.Status} {raw.Status}; type={err?.Type ?? "n/a"}; code={err?.Code ?? "n/a"}; "
            + $"param={err?.Param ?? "n/a"}; model={model ?? "n/a"}; message={Snippet(err?.Message ?? raw.Body, 1500)}";
        LogError(message);
        return new AiGatewayException(message)
        {
            Kind = kind,
            StatusCode = raw.Status,
            Model = model,
            ErrorType = err?.Type,
            ErrorCode = err?.Code,
            ErrorParam = err?.Param,
            ResponseBodySnippet = Snippet(raw.Body),
            ElapsedMs = raw.ElapsedMs,
            RetryAfterSeconds = raw.RetryAfterSeconds,
        };
    }

    private static string GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? n
            : (int?)null;

    private static string Fmt(int? n) => n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) : "n/a";

    internal static string Snippet(string text, int maxChars = 2000)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxChars ? text : text.Substring(0, maxChars) + "...(truncated)";
    }
}

public enum AiGatewayErrorKind
{
    Unknown = 0,

    Auth,

    Permission,

    Quota,

    RateLimit,

    ModelNotFound,

    RequestTooLarge,

    UnsupportedParameter,

    BadRequest,

    ContentFiltered,

    Server,

    Timeout,

    Network,

    Http,

    Parse,

    EmptyResponse,

    Truncated,
}

public sealed class AiGatewayException : Exception
{
    public AiGatewayException(string message) : base(message) { }
    public AiGatewayException(string message, Exception innerException) : base(message, innerException) { }

    public AiGatewayErrorKind Kind { get; init; } = AiGatewayErrorKind.Unknown;
    public HttpStatusCode? StatusCode { get; init; }

    public string Model { get; init; }

    public string ErrorType { get; init; }
    public string ErrorCode { get; init; }
    public string ErrorParam { get; init; }

    public string ResponseBodySnippet { get; init; }

    public long ElapsedMs { get; init; }
    public double? RetryAfterSeconds { get; init; }
}
