namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

public static class ZoomOAuthService
{

    public const string CallbackRoute = "api/v1/zoom/oauth-callback";

    public const string AuthorizeEndpoint = "https://zoom.us/oauth/authorize";
    public static string TokenEndpoint => TokenEndpointOverride ?? "https://zoom.us/oauth/token";
    public static string RevokeEndpoint => RevokeEndpointOverride ?? "https://zoom.us/oauth/revoke";

    internal static string TokenEndpointOverride = null;
    internal static string RevokeEndpointOverride = null;
    internal static Func<AppUser, string> AccessTokenOverride = null;

    private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly ConcurrentDictionary<Guid, CachedToken> _tokenCache = new ConcurrentDictionary<Guid, CachedToken>();
    private static readonly ConcurrentDictionary<Guid, string> _lastError = new ConcurrentDictionary<Guid, string>();

    private sealed class CachedToken
    {
        public string AccessToken;
        public DateTime ExpiresAtUtc;
    }

    private static TenantConfig.OAuthAppSettings Config => TenantConfig.AmbientZoom();

    internal static bool? EnabledOverride = null;

    public static bool IsEnabled => EnabledOverride ?? TenantConfig.AmbientZoom().Enabled;

    public static bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(Config.ClientId) && !string.IsNullOrWhiteSpace(Config.ClientSecret);

    public static string RedirectUri()
    {
        var configured = Config.RedirectURI;
        return string.IsNullOrWhiteSpace(configured) ? $"{OAuthState.InstanceBaseUrl()}/{CallbackRoute}" : configured.Trim();
    }

    public static bool IsConnected(AppUser user) =>
        user != null
        && !string.IsNullOrWhiteSpace(user.ZoomRefreshToken)
        && !string.IsNullOrWhiteSpace(user.ZoomEmail);

    public static string WhyNotConnected(AppUser user)
    {
        if (user == null) return App.Translations.Calendar.NoActivityOwner;
        if (IsConnected(user)) return null;
        return _lastError.TryGetValue(user.Id, out var error) && !string.IsNullOrWhiteSpace(error)
            ? Texts.Format(App.Translations.Calendar.ZoomConnectionLost, error)
            : App.Translations.Calendar.ZoomNotConnected;
    }

    public static string DescribeConnection(AppUser user)
    {
        if (user == null) return "";
        if (IsConnected(user)) return Texts.Format(App.Translations.Calendar.ConnectedAs, user.ZoomEmail);
        var why = WhyNotConnected(user);
        return string.IsNullOrWhiteSpace(why) ? App.Translations.Calendar.NotConnected : Texts.Format(App.Translations.Calendar.NotConnectedBecause, why);
    }

    public static string BuildAuthorizeUrl(AppUser user)
    {
        var query = new List<string>
        {
            "response_type=code",
            $"client_id={Uri.EscapeDataString(Config.ClientId ?? "")}",
            $"redirect_uri={Uri.EscapeDataString(RedirectUri())}",
            $"state={OAuthState.Sign(Config.ClientSecret, user.Id)}",
        };
        return $"{AuthorizeEndpoint}?{string.Join("&", query)}";
    }

    public static bool TryVerifyState(string state, out Guid userId)
    {
        foreach (var secret in TenantConfig.CandidateClientSecrets(TenantConfig.Zoom))
            if (OAuthState.TryVerify(secret, state, out userId)) return true;
        userId = Guid.Empty;
        return false;
    }

    public static OAuthTokenResult ExchangeCodeForToken(string code) => PostTokenRequest(new Dictionary<string, string>
    {
        ["grant_type"] = "authorization_code",
        ["code"] = code,
        ["redirect_uri"] = RedirectUri(),
    });

    public static OAuthTokenResult RefreshToken(string refreshToken) => PostTokenRequest(new Dictionary<string, string>
    {
        ["grant_type"] = "refresh_token",
        ["refresh_token"] = refreshToken,
    });

    private static AuthenticationHeaderValue BasicAuth() => new AuthenticationHeaderValue("Basic",
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Config.ClientId}:{Config.ClientSecret}")));

    private static OAuthTokenResult PostTokenRequest(Dictionary<string, string> form)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
            request.Headers.Authorization = BasicAuth();
            using var response = _http.SendAsync(request).GetAwaiter().GetResult();
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var result = OAuthTokenResult.Parse(response.IsSuccessStatusCode, body);

            if (!result.Success && result.ErrorDescription == body)
                result.ErrorDescription = ReadString(body, "reason") ?? body;
            return result;
        }
        catch (Exception ex)
        {
            return new OAuthTokenResult { Success = false, Error = "exception", ErrorDescription = ex.Message };
        }
    }

    private static string ReadString(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static OAuthConnectResult CompleteAuthorization(AppDatabase db, AppUser user, string code)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (user == null) return OAuthConnectResult.Fail(App.Translations.Integrations.UnknownUser);
        if (string.IsNullOrWhiteSpace(code)) return OAuthConnectResult.Fail(App.Translations.Integrations.ZoomReturnedAuthorizationCode);
        if (!IsConfigured()) return OAuthConnectResult.Fail(App.Translations.Integrations.ZoomConfiguredFeatureZoomClient);

        var result = ExchangeCodeForToken(code);
        if (!result.Success)
        {
            _lastError[user.Id] = result.Message;
            App.Log.Warning($"ZoomOAuthService.CompleteAuthorization({user.Email}): code exchange failed: {result.Message} (redirect_uri={RedirectUri()})");
            return OAuthConnectResult.Fail(Texts.Format(App.Translations.Integrations.ZoomRefusedAuthorizationCode, result.Message));
        }
        if (string.IsNullOrWhiteSpace(result.RefreshToken))
        {
            _lastError[user.Id] = "no refresh token returned";
            return OAuthConnectResult.Fail(App.Translations.Integrations.ZoomReturnedRefreshTokenConnect);
        }

        var email = ZoomMeetingService.ReadAccountEmail(result.AccessToken, out var error);
        if (string.IsNullOrWhiteSpace(email))
        {
            _lastError[user.Id] = error ?? "Zoom returned no e-mail";
            return OAuthConnectResult.Fail(Texts.Format(App.Translations.Integrations.ZoomDidSayWhichAccount, error));
        }

        user.ZoomEmail = email;
        user.ZoomRefreshToken = result.RefreshToken;
        db.SaveChanges();

        _tokenCache[user.Id] = new CachedToken
        {
            AccessToken = result.AccessToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, result.ExpiresIn - 60)),
        };
        _lastError.TryRemove(user.Id, out _);

        App.Log.Info($"ZoomOAuthService: user '{user.Email}' connected Zoom as '{email}'.");
        return OAuthConnectResult.Ok(Texts.Format(App.Translations.Integrations.ZoomConnectedAs, email));
    }

    public static void Disconnect(AppDatabase db, AppUser user)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (user == null) return;

        var refreshToken = user.ZoomRefreshToken;
        if (!string.IsNullOrWhiteSpace(refreshToken) && AccessTokenOverride == null && IsConfigured())
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{RevokeEndpoint}?token={Uri.EscapeDataString(refreshToken)}");
                request.Headers.Authorization = BasicAuth();
                using var response = _http.SendAsync(request).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    App.Log.Info($"ZoomOAuthService.Disconnect({user.Email}): revoke answered {(int)response.StatusCode} (already revoked or expired).");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"ZoomOAuthService.Disconnect({user.Email}): revoke failed: {ex.Message}");
            }
        }

        user.ZoomRefreshToken = "";
        if (user.VideoConference == VideoConference.ZOOM)
            user.VideoConference = VideoConference.AUTO;
        db.SaveChanges();

        InvalidateCache(user.Id);
        _lastError.TryRemove(user.Id, out _);
        App.Log.Info($"ZoomOAuthService: user '{user.Email}' disconnected Zoom.");
    }

    public static string GetValidAccessToken(AppDatabase db, AppUser user)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (!IsConnected(user))
            return null;

        if (AccessTokenOverride != null)
            return AccessTokenOverride(user);

        if (_tokenCache.TryGetValue(user.Id, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(1))
            return cached.AccessToken;

        var result = RefreshToken(user.ZoomRefreshToken);
        if (!result.Success)
        {
            if (result.Error == "invalid_grant" || result.Error == "invalid_request")
            {
                _lastError[user.Id] = result.ErrorDescription ?? result.Error;
                App.Log.Warning($"Zoom refresh token of user '{user.Email}' is no longer valid ({result.Message}) - they have to connect Zoom again.");
                user.ZoomRefreshToken = "";
                db.SaveChanges();
                InvalidateCache(user.Id);
            }
            else
            {
                App.Log.Warning($"Zoom token refresh failed for '{user.Email}': {result.Message}");
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(result.RefreshToken) && result.RefreshToken != user.ZoomRefreshToken)
        {
            user.ZoomRefreshToken = result.RefreshToken;
            db.SaveChanges();
        }

        _tokenCache[user.Id] = new CachedToken
        {
            AccessToken = result.AccessToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, result.ExpiresIn - 60)),
        };
        _lastError.TryRemove(user.Id, out _);
        return result.AccessToken;
    }

    public static void InvalidateCache(Guid userId) => _tokenCache.TryRemove(userId, out _);
}
