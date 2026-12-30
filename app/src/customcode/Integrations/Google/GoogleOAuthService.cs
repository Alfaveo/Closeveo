namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;

public static class GoogleOAuthService
{
    public const string CalendarScope = "https://www.googleapis.com/auth/calendar.events";
    public const string Scopes = CalendarScope + " openid email";

    public const string CallbackRoute = "api/v1/google/oauth-callback";

    public const string AuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
    public static string TokenEndpoint => TokenEndpointOverride ?? "https://oauth2.googleapis.com/token";

    internal static string TokenEndpointOverride = null;
    internal static Func<AppUser, string> AccessTokenOverride = null;

    private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly ConcurrentDictionary<Guid, CachedToken> _tokenCache = new ConcurrentDictionary<Guid, CachedToken>();

    private static readonly ConcurrentDictionary<Guid, string> _lastError = new ConcurrentDictionary<Guid, string>();

    private sealed class CachedToken
    {
        public string AccessToken;
        public DateTime ExpiresAtUtc;
    }

    private static TenantConfig.OAuthAppSettings Config => TenantConfig.AmbientGoogle();

    public static bool IsEnabled => TenantConfig.AmbientGoogle().Enabled;

    public static bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(Config.ClientId) && !string.IsNullOrWhiteSpace(Config.ClientSecret);

    public const string DefaultRelayRedirectUri = "https://www.closeveo.com/crm-relay/google-oauth";

    public static string RedirectUri()
    {
        var configured = Config.RedirectURI;
        return string.IsNullOrWhiteSpace(configured) ? DefaultRelayRedirectUri : configured.Trim();
    }

    public static bool IsConnected(AppUser user) =>
        user != null
        && !string.IsNullOrWhiteSpace(user.GoogleRefreshToken)
        && !string.IsNullOrWhiteSpace(user.GoogleEmail);

    public static bool WasLost(AppUser user) =>
        user != null && !IsConnected(user) && _lastError.TryGetValue(user.Id, out var error) && !string.IsNullOrWhiteSpace(error);

    public static string WhyNotConnected(AppUser user)
    {
        if (user == null) return App.Translations.Calendar.NoActivityOwner;
        if (IsConnected(user)) return null;
        return _lastError.TryGetValue(user.Id, out var error) && !string.IsNullOrWhiteSpace(error)
            ? Texts.Format(App.Translations.Calendar.ConnectionLost, "Google", error)
            : App.Translations.Calendar.GoogleNotConnected;
    }

    public static string DescribeConnection(AppUser user)
    {
        if (user == null) return "";
        if (IsConnected(user)) return Texts.Format(App.Translations.Calendar.ConnectedAs, user.GoogleEmail);
        var why = WhyNotConnected(user);
        return string.IsNullOrWhiteSpace(why) ? App.Translations.Calendar.NotConnected : Texts.Format(App.Translations.Calendar.NotConnectedBecause, why);
    }

    public static string BuildAuthorizeUrl(AppUser user)
    {
        var query = new List<string>
        {
            $"client_id={Uri.EscapeDataString(Config.ClientId ?? "")}",
            "response_type=code",
            $"redirect_uri={Uri.EscapeDataString(RedirectUri())}",
            $"scope={Uri.EscapeDataString(Scopes)}",

            "access_type=offline",
            "prompt=consent",
            "include_granted_scopes=true",
            $"state={OAuthState.Sign(Config.ClientSecret, user.Id)}",
        };

        var hint = !string.IsNullOrWhiteSpace(user.GoogleEmail) ? user.GoogleEmail : user.Email;
        if (!string.IsNullOrWhiteSpace(hint))
            query.Add($"login_hint={Uri.EscapeDataString(hint.Trim())}");

        return $"{AuthorizeEndpoint}?{string.Join("&", query)}";
    }

    public static bool TryVerifyState(string state, out Guid userId)
    {
        foreach (var secret in TenantConfig.CandidateClientSecrets(TenantConfig.Google))
            if (OAuthState.TryVerify(secret, state, out userId)) return true;
        userId = Guid.Empty;
        return false;
    }

    public static OAuthTokenResult ExchangeCodeForToken(string code) => PostTokenRequest(new Dictionary<string, string>
    {
        ["code"] = code,
        ["client_id"] = Config.ClientId,
        ["client_secret"] = Config.ClientSecret,
        ["redirect_uri"] = RedirectUri(),
        ["grant_type"] = "authorization_code",
    });

    public static OAuthTokenResult RefreshToken(string refreshToken) => PostTokenRequest(new Dictionary<string, string>
    {
        ["refresh_token"] = refreshToken,
        ["client_id"] = Config.ClientId,
        ["client_secret"] = Config.ClientSecret,
        ["grant_type"] = "refresh_token",
    });

    private static OAuthTokenResult PostTokenRequest(Dictionary<string, string> form)
    {
        try
        {
            var response = _http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form)).GetAwaiter().GetResult();
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return OAuthTokenResult.Parse(response.IsSuccessStatusCode, body);
        }
        catch (Exception ex)
        {
            return new OAuthTokenResult { Success = false, Error = "exception", ErrorDescription = ex.Message };
        }
    }

    internal static bool GrantsCalendar(string scope) =>
        (scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(s => s == CalendarScope || s == "https://www.googleapis.com/auth/calendar");

    public static OAuthConnectResult CompleteAuthorization(AppDatabase db, AppUser user, string code)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (user == null) return OAuthConnectResult.Fail(App.Translations.Integrations.UnknownUser);
        if (string.IsNullOrWhiteSpace(code)) return OAuthConnectResult.Fail(App.Translations.Integrations.GoogleReturnedAuthorizationCode);
        if (!IsConfigured()) return OAuthConnectResult.Fail(App.Translations.Integrations.GooglecalendarConfiguredClientidClientsecret);

        var result = ExchangeCodeForToken(code);
        if (!result.Success)
        {
            _lastError[user.Id] = result.Message;
            App.Log.Warning($"GoogleOAuthService.CompleteAuthorization({user.Email}): code exchange failed: {result.Message} "
                + $"(redirect_uri={RedirectUri()})");
            return OAuthConnectResult.Fail(Texts.Format(App.Translations.Integrations.GoogleRefusedAuthorizationCode, result.Message));
        }

        if (string.IsNullOrWhiteSpace(result.RefreshToken))
        {
            _lastError[user.Id] = "no refresh token returned";
            App.Log.Warning($"GoogleOAuthService.CompleteAuthorization({user.Email}): no refresh token in the response (scope '{result.Scope}').");
            return OAuthConnectResult.Fail(App.Translations.Integrations.GoogleNoRefreshToken);
        }

        if (!GrantsCalendar(result.Scope))
        {
            _lastError[user.Id] = "the calendar permission was not granted";
            App.Log.Warning($"GoogleOAuthService.CompleteAuthorization({user.Email}): calendar scope missing (granted '{result.Scope}').");
            return OAuthConnectResult.Fail(App.Translations.Integrations.GoogleDidGrantAccessCalendar);
        }

        var signedInAs = OAuthState.TryReadEmailFromIdToken(result.IdToken, "email");
        if (string.IsNullOrWhiteSpace(signedInAs))
        {
            _lastError[user.Id] = "Google returned no e-mail";
            return OAuthConnectResult.Fail(App.Translations.Integrations.GoogleDidSayWhichAccount);
        }

        if (MicrosoftOAuthService.IsConnected(user))
        {
            App.Log.Info($"GoogleOAuthService: user '{user.Email}' connected Google, their Microsoft calendar is disconnected (one calendar per user).");
            MicrosoftOAuthService.Disconnect(db, user);
        }

        user.GoogleEmail = signedInAs;
        user.GoogleRefreshToken = result.RefreshToken;

        user.GoogleCalendarSyncToken = "";

        user.CreateOutlookEvents = true;
        db.SaveChanges();

        InvalidateCache(user.Id);
        _tokenCache[user.Id] = new CachedToken
        {
            AccessToken = result.AccessToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, result.ExpiresIn - 60)),
        };
        _lastError.TryRemove(user.Id, out _);

        App.Log.Info($"GoogleOAuthService: user '{user.Email}' connected the Google calendar as '{signedInAs}' (scope '{result.Scope}').");
        return OAuthConnectResult.Ok(Texts.Format(App.Translations.Integrations.GoogleConnectedAs, signedInAs));
    }

    public static void Disconnect(AppDatabase db, AppUser user)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (user == null) return;

        var refreshToken = user.GoogleRefreshToken;
        if (!string.IsNullOrWhiteSpace(refreshToken) && AccessTokenOverride == null)
        {
            try
            {
                var response = _http.PostAsync(RevokeEndpoint, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken }))
                    .GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    App.Log.Info($"GoogleOAuthService.Disconnect({user.Email}): revoke answered {(int)response.StatusCode} (already revoked or expired).");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"GoogleOAuthService.Disconnect({user.Email}): revoke failed: {ex.Message}");
            }
        }

        user.GoogleRefreshToken = "";
        user.GoogleCalendarSyncToken = "";
        user.CreateOutlookEvents = false;
        db.SaveChanges();

        InvalidateCache(user.Id);
        _lastError.TryRemove(user.Id, out _);
        App.Log.Info($"GoogleOAuthService: user '{user.Email}' disconnected the Google calendar.");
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

        var result = RefreshToken(user.GoogleRefreshToken);
        if (!result.Success)
        {
            if (result.Error == "invalid_grant")
            {

                _lastError[user.Id] = result.ErrorDescription?.Split('.').FirstOrDefault()?.Trim() ?? "invalid_grant";
                App.Log.Warning($"Google refresh token of user '{user.Email}' is no longer valid (invalid_grant: "
                    + $"{result.ErrorDescription}) - they have to connect their Google calendar again.");
                try
                {
                    user.GoogleRefreshToken = "";
                    db.SaveChanges();
                }
                catch (InvalidOperationException)
                {

                }
                InvalidateCache(user.Id);
            }
            else
            {

                App.Log.Warning($"Google token refresh failed for '{user.Email}': {result.Message}");
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(result.RefreshToken) && result.RefreshToken != user.GoogleRefreshToken)
        {
            try
            {
                user.GoogleRefreshToken = result.RefreshToken;
                db.SaveChanges();
            }
            catch (InvalidOperationException)
            {

            }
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
