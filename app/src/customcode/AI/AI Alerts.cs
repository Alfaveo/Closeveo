namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

public enum AiFaultKind
{
    Unknown = 0,

    Credit,

    ApiKey,

    Permission,

    ModelNotFound,

    RequestTooLarge,

    RateLimit,

    Overloaded,

    Timeout,

    Network,
}

public static class AiAlerts
{

    private static readonly TimeSpan QuietPeriod = TimeSpan.FromHours(1);

    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);

    private const int RepeatThreshold = 3;

    private const int MessageLimit = 1200;

    private static readonly object Gate = new object();
    private static readonly Dictionary<AiFaultKind, DateTime> LastSent = new Dictionary<AiFaultKind, DateTime>();
    private static readonly Dictionary<AiFaultKind, List<DateTime>> Hits = new Dictionary<AiFaultKind, List<DateTime>>();

    [ThreadStatic]
    private static string _context;

    public static string Context
    {
        get { return _context; }
        set { _context = value; }
    }

    public static void Report(AppDatabase db, Exception ex, string model, string detail = null)
    {
        try
        {
            ReportCore(db, ex, model, detail);
        }
        catch (Exception alertEx)
        {

            App.Log.Warning($"AiAlerts: the alert could not be processed ({alertEx.Message}).");
        }
    }

    private static void ReportCore(AppDatabase db, Exception ex, string model, string detail)
    {
        var kind = Classify(ex);

        var providerName = AiGatewayClient.ProviderName(model);

        if (!ShouldSend(kind, out int burst))
            return;

        var recipients = Recipients(db);
        if (recipients.Count == 0)
        {
            App.Log.Warning($"AiAlerts: {Headline(kind, providerName)} — nobody to send it to, "
                + "no user has General Notifications on.");
            return;
        }

        var subject = $"AI CRM: {Headline(kind, providerName)}";
        var html = AppTemplates.Notify.Main.Render(new TemplateObject.MainNotifyModel
        {
            Title = Headline(kind, providerName),
            Message = Advice(kind, model),
            Content = Body(kind, providerName, model, detail, ex, burst),
            Link = App.Urls.Pages.AILog_list.Generate(),
        });

        int queued = 0;
        foreach (var recipient in recipients)
        {
            try
            {

                if (MailQueueUtils.EnqueueNotification(db, recipient, subject, html) != null)
                    queued++;
            }
            catch (Exception mailEx)
            {

                App.Log.Warning($"AiAlerts: queueing the alert for {recipient} failed ({mailEx.Message}).");
            }
        }

        App.Log.Error($"AiAlerts: {Headline(kind, providerName)} — alert queued for {queued} recipients "
            + $"({string.Join(", ", recipients)}), model '{model}', context '{Context ?? "—"}'."
            + (TenantConfig.AmbientSmtp().Enabled ? "" : " WARNING: no application mailer is on (tenant SMTP or feature Emails), the mailer sent nothing."));
    }

    private static int RequiredHits(AiFaultKind kind)
    {
        switch (kind)
        {
            case AiFaultKind.Credit:
            case AiFaultKind.ApiKey:
            case AiFaultKind.Permission:
            case AiFaultKind.ModelNotFound:
                return 1;
            default:
                return RepeatThreshold;
        }
    }

    private static bool ShouldSend(AiFaultKind kind, out int burst)
    {
        var now = DateTime.Now;
        lock (Gate)
        {
            List<DateTime> hits;
            if (!Hits.TryGetValue(kind, out hits))
            {
                hits = new List<DateTime>();
                Hits[kind] = hits;
            }

            hits.Add(now);
            hits.RemoveAll(t => now - t > RepeatWindow);
            burst = hits.Count;

            if (burst < RequiredHits(kind))
                return false;

            DateTime last;
            if (LastSent.TryGetValue(kind, out last) && now - last < QuietPeriod)
                return false;

            LastSent[kind] = now;
            hits.Clear();
            return true;
        }
    }

    public static AiFaultKind Classify(Exception ex)
    {
        if (ex == null)
            return AiFaultKind.Unknown;

        var marked = MarkedKind(ex);
        if (marked.HasValue)
            return marked.Value;

        var text = Flatten(ex).ToLowerInvariant();

        if (Any(text, "credit balance", "plans & billing", "insufficient_quota", "billing_error",
                      "payment required", "paymentrequired", "credit_balance_exhausted",
                      "spend_limit_exceeded", "usage_limit_exceeded", "billing_hard_limit",
                      "budget has been exceeded", "budget_exceeded", "exceededbudget"))
            return AiFaultKind.Credit;

        var gateway = FindGatewayException(ex);
        if (gateway != null)
        {
            switch (gateway.Kind)
            {
                case AiGatewayErrorKind.Auth: return AiFaultKind.ApiKey;
                case AiGatewayErrorKind.Permission: return AiFaultKind.Permission;
                case AiGatewayErrorKind.Quota: return AiFaultKind.Credit;
                case AiGatewayErrorKind.RateLimit: return AiFaultKind.RateLimit;
                case AiGatewayErrorKind.ModelNotFound: return AiFaultKind.ModelNotFound;
                case AiGatewayErrorKind.RequestTooLarge: return AiFaultKind.RequestTooLarge;
                case AiGatewayErrorKind.Server: return AiFaultKind.Overloaded;
                case AiGatewayErrorKind.Timeout: return AiFaultKind.Timeout;
                case AiGatewayErrorKind.Network: return AiFaultKind.Network;
            }
        }

        if (Any(text, "authentication_error", "invalid x-api-key", "api key not valid", "api_key_invalid",
                      "ai gateway api key is empty", "feature aigateway is disabled", "invalid proxy server token",
                      "token_not_found_in_db", "invalid_api_key", "incorrect api key", "unauthorized"))
            return AiFaultKind.ApiKey;

        if (Any(text, "permission_error", "permission_denied", "forbidden", "team_model_access_denied",
                      "team not allowed to access model", "key not allowed to access model"))
            return AiFaultKind.Permission;

        if (Any(text, "not_found_error", "model_not_found", "notfound", "no healthy deployments",
                      "without the provider prefix", "has no model.", "has no ai model",
                      "invalid model name", "not a valid model", "llm provider not provided"))
            return AiFaultKind.ModelNotFound;

        if (Any(text, "request_too_large", "prompt is too long", "requestentitytoolarge",
                      "context_length_exceeded", "maximum context length", "contextwindowexceeded"))
            return AiFaultKind.RequestTooLarge;

        if (Any(text, "rate_limit", "resource_exhausted", "too many requests", "toomanyrequests", "slow_down"))
            return AiFaultKind.RateLimit;

        if (Any(text, "overloaded", "api_error", "internalservererror", "serviceunavailable",
                      "badgateway", "gatewaytimeout", "anthropic 529", "server_error",
                      "service_unavailable_error"))
            return AiFaultKind.Overloaded;

        if (ex is TaskCanceledException || ex is TimeoutException || Any(text, "timed out", "timeout"))
            return AiFaultKind.Timeout;

        if (ex is SocketException || ex.InnerException is SocketException
            || Any(text, "no such host", "connection refused", "connection reset", "ssl"))
            return AiFaultKind.Network;

        return AiFaultKind.Unknown;
    }

    private static bool Any(string haystack, params string[] needles)
        => needles.Any(n => haystack.IndexOf(n, StringComparison.Ordinal) >= 0);

    public const string FaultKindKey = "Closeveo.AiFaultKind";

    public static T Mark<T>(T ex, AiFaultKind kind) where T : Exception
    {
        if (ex != null)
            ex.Data[FaultKindKey] = kind;
        return ex;
    }

    private static AiFaultKind? MarkedKind(Exception ex)
    {
        for (var depth = 0; ex != null && depth < 5; depth++)
        {
            if (ex.Data != null && ex.Data.Contains(FaultKindKey) && ex.Data[FaultKindKey] is AiFaultKind kind)
                return kind;
            ex = ex is AggregateException agg && agg.InnerExceptions.Count > 0 ? agg.InnerExceptions[0] : ex.InnerException;
        }
        return null;
    }

    private static AiGatewayException FindGatewayException(Exception ex)
    {
        for (var depth = 0; ex != null && depth < 5; depth++)
        {
            if (ex is AiGatewayException g)
                return g;
            ex = ex is AggregateException agg && agg.InnerExceptions.Count > 0 ? agg.InnerExceptions[0] : ex.InnerException;
        }
        return null;
    }

    private static string Flatten(Exception ex)
    {
        var sb = new StringBuilder();
        var current = ex;
        int depth = 0;
        while (current != null && depth++ < 5)
        {
            sb.Append(current.GetType().Name).Append(": ").Append(current.Message).Append('\n');
            current = current.InnerException;
        }
        return sb.ToString();
    }

    private static string Headline(AiFaultKind kind, string provider)
    {
        switch (kind)
        {
            case AiFaultKind.Credit: return $"{provider} is out of credit — AI features are down";
            case AiFaultKind.ApiKey: return $"{provider} rejects the API key — AI features are down";
            case AiFaultKind.Permission: return $"{provider} rejects the key's permissions";
            case AiFaultKind.ModelNotFound: return $"{provider} does not know the configured model";
            case AiFaultKind.RequestTooLarge: return $"Input exceeds the model limit ({provider})";
            case AiFaultKind.RateLimit: return $"{provider} keeps throttling us (rate limit)";
            case AiFaultKind.Overloaded: return $"{provider} is repeatedly unavailable";
            case AiFaultKind.Timeout: return $"Calls to {provider} keep timing out";
            case AiFaultKind.Network: return $"Cannot reach the {provider} API";
            default: return $"Repeated AI error ({provider})";
        }
    }

    private const string FeatureName = "Settings › Modules › AI";

    private static string Advice(AiFaultKind kind, string model)
    {
        switch (kind)
        {
            case AiFaultKind.Credit:
                return "Credit ran out — either the virtual key budget on the AI gateway (LiteLLM: Keys → Budget) "
                     + "or the credit of the provider behind the gateway (Anthropic: Plans & Billing, OpenAI: Billing, Google: Cloud Billing). "
                     + "Until then no model call gets through — activities keep their unedited template.";
            case AiFaultKind.ApiKey:
                return $"Check the API key and the gateway address in {FeatureName}. "
                     + "If the gateway key is fine, the gateway itself is rejecting the provider key — check it in LiteLLM. "
                     + "No model call gets through.";
            case AiFaultKind.Permission:
                return "The gateway virtual key has no access to this model (LiteLLM: allowed models of the key or team), "
                     + "or the organisation is blocked at the provider.";
            case AiFaultKind.ModelNotFound:
                return $"Model \"{model}\" cannot be used. Check the AI Model in settings: Model must be the full gateway name "
                     + "(e.g. gemini/gemini-3.7-flash), without typos, and the gateway must offer it (model list in LiteLLM). "
                     + "The prompt must have an AI Model selected.";
            case AiFaultKind.RequestTooLarge:
                return "The model input exceeds its limit, typically a call transcript that is too long. "
                     + "These activities will not finish even on retry.";
            case AiFaultKind.RateLimit:
                return "We are exceeding the provider's rate limit. If it does not stop on its own, raise "
                     + "the limit at the provider or spread out the batch processing.";
            case AiFaultKind.Overloaded:
                return "The provider is overloaded or down. It usually passes on its own and the hourly "
                     + "AI Activity Recovery finishes the pending activities.";
            case AiFaultKind.Timeout:
                return "Model calls did not finish within the limit. If it continues, it is most likely an outage "
                     + "on the provider side.";
            case AiFaultKind.Network:
                return $"The application could not reach the AI gateway ({SafeBaseUrl()}) — network, DNS or firewall.";
            default:
                return "Model calls keep failing. Error details are below and in the AI Log.";
        }
    }

    private static string SafeBaseUrl()
    {
        try { return AiGatewayClient.BaseUrl; }
        catch (Exception) { return "AI gateway"; }
    }

    private static string Body(AiFaultKind kind, string provider, string model, string detail, Exception ex, int burst)
    {
        var rows = new StringBuilder();
        Row(rows, "When", DateTime.Now.ToString("d.M.yyyy H:mm:ss"));
        Row(rows, "Provider", provider);
        Row(rows, "Model", string.IsNullOrWhiteSpace(model) ? "—" : model);
        if (!string.IsNullOrWhiteSpace(detail))
            Row(rows, "Settings", detail);
        Row(rows, "Gateway", SafeBaseUrl());
        Row(rows, "Error kind", kind.ToString());
        Row(rows, "Where it failed", string.IsNullOrWhiteSpace(Context) ? "—" : Context);
        if (burst > 1)
            Row(rows, "Occurrences", $"{burst}× in the last {(int)RepeatWindow.TotalMinutes} minutes");

        var technical = WebUtility.HtmlEncode(Truncate(Flatten(ex), MessageLimit));

        return "<table cellpadding=\"4\" cellspacing=\"0\" style=\"border-collapse:collapse;font-size:14px\">"
             + rows
             + "</table>"
             + $"<p style=\"font-size:12px;color:#666;white-space:pre-wrap;margin-top:12px\">{technical}</p>"
             + $"<p style=\"font-size:12px;color:#666\">The next alert about this error comes in "
             + $"{(int)QuietPeriod.TotalMinutes} minutes at the earliest, even if more activities fail meanwhile.</p>";
    }

    private static void Row(StringBuilder sb, string label, string value)
    {
        sb.Append("<tr><td style=\"color:#666;padding-right:12px\">")
          .Append(WebUtility.HtmlEncode(label))
          .Append("</td><td><b>")
          .Append(WebUtility.HtmlEncode(value ?? ""))
          .Append("</b></td></tr>");
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text.Substring(0, max) + "…(truncated)";
    }

    private static IReadOnlyList<string> Recipients(AppDatabase db)
    {
        return db.AppUserSet
            .ToArray()
            .Where(u => u.GeneralNotifications && !string.IsNullOrWhiteSpace(u.Email))
            .Select(u => u.Email.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
