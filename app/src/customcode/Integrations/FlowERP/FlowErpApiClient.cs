#if PARTNER_CLIENTS
namespace Closeveo;

using System;
using System.Collections.Generic;
using Alfaveo.FlowErp.Client;

public static class FlowErpApiClient
{

    public const string ApiKeyVariable = "JV_FLOWERP_API_KEY";

    public const string UrlVariable = "JV_FLOWERP_URL";

    public const string TimeoutVariable = "JV_FLOWERP_TIMEOUT_SECONDS";

    public const string AutoExportVariable = "JV_FLOWERP_AUTO_EXPORT";
    public const string UnitVariable = "JV_FLOWERP_UNIT";

    private const int DefaultTimeoutSeconds = 30;

    private static TimeSpan RequestTimeout
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable(TimeoutVariable);
            return int.TryParse(raw, out var seconds) && seconds > 0 && seconds <= 600
                ? TimeSpan.FromSeconds(seconds)
                : TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        }
    }

    internal static Action<string> LogInfo = m => App.Log.Info(m);
    internal static Action<string> LogWarning = m => App.Log.Warning(m);

    private static string Tail(string key) =>
        string.IsNullOrEmpty(key) || key.Length <= 4 ? "?" : key.Substring(key.Length - 4);

    private static IFlowErpClient Instance;
    private static string InstanceKey;

    internal static Func<(string Key, string BaseUrl)> FeatureConfig = () => (null, null);

    private static (string Key, string BaseUrl) Feature()
    {
        try
        {
            return FeatureConfig();
        }
        catch (Exception)
        {

            return (null, null);
        }
    }

    public static string ApiKey =>
        FirstFilled(Feature().Key, Environment.GetEnvironmentVariable(ApiKeyVariable));

    public static string BaseUrl =>
        FirstFilled(Feature().BaseUrl, Environment.GetEnvironmentVariable(UrlVariable));

    internal static Func<(bool AutoExport, string Unit, bool SyncFromErp)> FeatureBehaviour = () => (false, null, false);

    private static (bool AutoExport, string Unit, bool SyncFromErp) Behaviour()
    {
        try { return FeatureBehaviour(); }
        catch (Exception) { return (false, null, false); }
    }

    public const string SyncFromErpVariable = "JV_FLOWERP_SYNC_FROM_ERP";

    public static bool SyncFromErp =>
        Behaviour().SyncFromErp
        || string.Equals(Environment.GetEnvironmentVariable(SyncFromErpVariable), "true", StringComparison.OrdinalIgnoreCase);

    public static bool AutoExportOnWon =>
        Behaviour().AutoExport
        || string.Equals(Environment.GetEnvironmentVariable(AutoExportVariable), "true", StringComparison.OrdinalIgnoreCase);

    public static string DefaultUnitOfMeasure =>
        FirstFilled(Environment.GetEnvironmentVariable(UnitVariable), Behaviour().Unit) ?? "Piece";

    private static string ConfigSource(string featureValue, string variableName) =>
        !string.IsNullOrWhiteSpace(featureValue) ? "Feature" : $"env {variableName}";

    private static string FirstFilled(string first, string second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim()
        : !string.IsNullOrWhiteSpace(second) ? second.Trim()
        : null;

    public static string ResolvedBaseUrl => BaseUrl ?? "(not set)";

    public static bool IsEnabled =>
        !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(BaseUrl);

    public static IFlowErpClient Client
    {
        get
        {
            var feature = Feature();
            var key = FirstFilled(feature.Key, Environment.GetEnvironmentVariable(ApiKeyVariable));
            var url = FirstFilled(feature.BaseUrl, Environment.GetEnvironmentVariable(UrlVariable));

            if (string.IsNullOrWhiteSpace(key))
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowErpNoKey, ApiKeyVariable));

            if (string.IsNullOrWhiteSpace(url))
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowErpNoUrl, UrlVariable));

            if (!Uri.TryCreate(url, UriKind.Absolute, out var address))
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpAddressValidAbsoluteUrl, url));

            var fingerprint = key + "|" + url;
            if (Instance != null && InstanceKey == fingerprint)
                return Instance;

            lock (typeof(FlowErpApiClient))
            {
                if (Instance == null || InstanceKey != fingerprint)
                {
                    var timeout = RequestTimeout;

                    Instance = FlowErpClientFactory.Create(options =>
                    {
                        options.ApiKey = key;
                        options.Timeout = timeout;
                        options.BaseAddress = address;
                    });
                    InstanceKey = fingerprint;

                    LogInfo($"FlowErpApiClient: target {url} ({ConfigSource(feature.BaseUrl, UrlVariable)}), "
                        + $"timeout {timeout.TotalSeconds:0}s, key ...{Tail(key)} "
                        + $"({ConfigSource(feature.Key, ApiKeyVariable)}).");
                }
            }

            return Instance;
        }
    }

    private static readonly Dictionary<string, (string Fingerprint, IFlowErpClient Client)> ByTarget = new Dictionary<string, (string, IFlowErpClient)>(StringComparer.OrdinalIgnoreCase);

    public static IFlowErpClient ClientFor(ErpTargetSpec target)
    {

        if (target == null || (target.IsDefault && string.IsNullOrWhiteSpace(target.ApiKey)))
            return Client;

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
            var client = FlowErpClientFactory.Create(options =>
            {
                options.ApiKey = target.ApiKey;
                options.Timeout = timeout;
                options.BaseAddress = address;
            });
            ByTarget[target.Code] = (fingerprint, client);
            LogInfo($"FlowErpApiClient: target {target.Code} at {target.Url}, timeout {timeout.TotalSeconds:0}s, key ...{Tail(target.ApiKey)}.");
            return client;
        }
    }
}
#endif
