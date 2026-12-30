#if PARTNER_CLIENTS
namespace Closeveo;

using System;
using System.Collections.Generic;
using Alfaveo.FaktApp.Client.Client;
using Alfaveo.FaktApp.Client.Client.Abstractions;
using Alfaveo.FaktApp.Client.Client.Configuration;

public static class FaktAppApiClient
{
    public const string TimeoutVariable = "JV_FAKTAPP_TIMEOUT_SECONDS";
    private const int DefaultTimeoutSeconds = 30;

    internal static Action<string> LogInfo = m => App.Log.Info(m);

    private static readonly Dictionary<string, (string Fingerprint, IFaktAppClient Client)> ByTarget = new Dictionary<string, (string, IFaktAppClient)>(StringComparer.OrdinalIgnoreCase);

    private static TimeSpan RequestTimeout
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable(TimeoutVariable);
            return int.TryParse(raw, out var seconds) && seconds > 0 && seconds <= 600 ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        }
    }

    public static IFaktAppClient ClientFor(ErpTargetSpec target)
    {
        if (target == null)
            throw new BusinessException(App.Translations.Integrations.ThereFaktappTarget);
        if (string.IsNullOrWhiteSpace(target.ApiKey))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.ErpTargetHasApiKey, target.Label));
        if (!Uri.TryCreate(target.Url ?? "", UriKind.Absolute, out var address))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.ErpTargetValidAbsoluteUrl, target.Label, target.Url));

        var fingerprint = target.ApiKey + "|" + target.Url;
        lock (ByTarget)
        {
            if (ByTarget.TryGetValue(target.Code, out var cached) && cached.Fingerprint == fingerprint)
                return cached.Client;
            var timeout = RequestTimeout;
            var client = FaktAppClientFactory.Create(options =>
            {
                options.BaseUrl = address;
                options.Timeout = timeout;
                options.Auth = new ApiKeyHeader { Value = target.ApiKey };
            });
            ByTarget[target.Code] = (fingerprint, client);
            LogInfo($"FaktAppApiClient: target {target.Code} at {target.Url}, timeout {timeout.TotalSeconds:0}s, key ...{Tail(target.ApiKey)}.");
            return client;
        }
    }

    private static string Tail(string key) => string.IsNullOrEmpty(key) || key.Length <= 4 ? "?" : key.Substring(key.Length - 4);
}
#endif
