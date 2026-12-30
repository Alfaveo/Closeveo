namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;

public static class MicrosoftOAuthService
{

    public const string DelegatedScopes = "offline_access openid email User.Read Calendars.ReadWrite";

    public const string MailScopes = "Mail.ReadWrite Mail.Send Mail.ReadWrite.Shared Mail.Send.Shared";

    public const string CallbackRoute = "api/v1/microsoft/oauth-callback";

    public const string ResponseMode = "fragment";

    private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly ConcurrentDictionary<Guid, CachedToken> _tokenCache = new ConcurrentDictionary<Guid, CachedToken>();

    private static readonly ConcurrentDictionary<Guid, string> _pendingRefreshToken = new ConcurrentDictionary<Guid, string>();

    private static string CurrentRefreshToken(AppUser user) =>
        _pendingRefreshToken.TryGetValue(user.Id, out var pending) && !string.IsNullOrWhiteSpace(pending)
            ? pending
            : user.MicrosoftRefreshToken;

    private static void TryPersistRefreshToken(AppDatabase db, AppUser user, string newRefreshToken)
    {
        if (string.IsNullOrWhiteSpace(newRefreshToken))
            return;
        try
        {
            user.MicrosoftRefreshToken = newRefreshToken;
            db.SaveChanges();
            _pendingRefreshToken.TryRemove(user.Id, out _);
        }
        catch (InvalidOperationException)
        {
            _pendingRefreshToken[user.Id] = newRefreshToken;
        }
    }

    private static void TryFlushPendingRefreshToken(AppDatabase db, AppUser user)
    {
        if (_pendingRefreshToken.TryGetValue(user.Id, out var pending) && !string.IsNullOrWhiteSpace(pending))
            TryPersistRefreshToken(db, user, pending);
    }

    private static readonly ConcurrentDictionary<Guid, string> _lastError = new ConcurrentDictionary<Guid, string>();

    private sealed class CachedToken
    {
        public string AccessToken;
        public DateTime ExpiresAtUtc;
    }

    public sealed class TokenResult
    {
        public bool Success;
        public string AccessToken;
        public string RefreshToken;
        public string IdToken;
        public string Scope;
        public int ExpiresIn;
        public string Error;
        public string ErrorDescription;

        public string Message => Success ? "OK" : $"{Error}: {ErrorDescription}";
    }

    public sealed class ConnectResult
    {
        public bool Success;
        public string Message;
        public static ConnectResult Ok(string message) => new ConnectResult { Success = true, Message = message };
        public static ConnectResult Fail(string message) => new ConnectResult { Success = false, Message = message };
    }

    private static TenantConfig.OAuthAppSettings Config => TenantConfig.AmbientMicrosoft();

    public static string Authority()
    {
        var authority = Config.Authority;
        return string.IsNullOrWhiteSpace(authority) ? (Config.TenantId ?? "").Trim() : authority.Trim();
    }

    public const string DefaultRelayRedirectUri = "https://www.closeveo.com/crm-relay/microsoft-oauth";

    public static string RedirectUri()
    {
        var configured = Config.RedirectURI;
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        return DefaultRelayRedirectUri;
    }

    public static bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(Config.ClientId)
        && !string.IsNullOrWhiteSpace(Config.ClientSecret)
        && !string.IsNullOrWhiteSpace(Authority());

    public static bool IsConnected(AppUser user) =>
        user != null
        && user.MicrosoftUseDelegatedPermissions
        && !string.IsNullOrWhiteSpace(user.MicrosoftRefreshToken)
        && !string.IsNullOrWhiteSpace(user.MicrosoftEmail);

    public static bool WasLost(AppUser user) =>
        user != null && !string.IsNullOrWhiteSpace(user.MicrosoftEmail) && !IsConnected(user)
        && _lastError.TryGetValue(user.Id, out var error) && !string.IsNullOrWhiteSpace(error);

    public static string WhyNotConnected(AppUser user)
    {
        if (user == null) return App.Translations.Calendar.NoActivityOwner;
        if (string.IsNullOrWhiteSpace(user.MicrosoftEmail)) return App.Translations.Calendar.MicrosoftNoEmail;
        if (!user.MicrosoftUseDelegatedPermissions || string.IsNullOrWhiteSpace(user.MicrosoftRefreshToken))
        {
            return _lastError.TryGetValue(user.Id, out var error) && !string.IsNullOrWhiteSpace(error)
                ? Texts.Format(App.Translations.Calendar.ConnectionLost, "Microsoft", error)
                : App.Translations.Calendar.MicrosoftNotConnected;
        }
        return null;
    }

    public static string DescribeConnection(AppUser user)
    {
        if (user == null) return "";
        if (IsConnected(user)) return Texts.Format(App.Translations.Calendar.ConnectedAs, user.MicrosoftEmail);
        var why = WhyNotConnected(user);
        return string.IsNullOrWhiteSpace(why) ? App.Translations.Calendar.NotConnected : Texts.Format(App.Translations.Calendar.NotConnectedBecause, why);
    }

    public static string BuildAuthorizeUrl(AppUser user) => BuildAuthorizeUrl(user, false);

    public static string BuildAuthorizeUrl(AppUser user, bool withMail)
    {
        var state = SignState(user.Id);
        var scopes = withMail ? $"{DelegatedScopes} {MailScopes}" : DelegatedScopes;
        var query = new List<string>
            {
                $"client_id={Uri.EscapeDataString(Config.ClientId ?? "")}",
                "response_type=code",
                $"redirect_uri={Uri.EscapeDataString(RedirectUri())}",
                $"response_mode={ResponseMode}",
                $"scope={Uri.EscapeDataString(scopes)}",
                $"state={state}"
            };

        if (!string.IsNullOrWhiteSpace(user.MicrosoftEmail))
            query.Add($"login_hint={Uri.EscapeDataString(user.MicrosoftEmail)}");
        else
            query.Add("prompt=select_account");

        return $"https://login.microsoftonline.com/{Authority()}/oauth2/v2.0/authorize?{string.Join("&", query)}";
    }

    public static string InstanceBaseUrl() => OAuthState.InstanceBaseUrl();

    private static string SignState(Guid userId) => OAuthState.Sign(Config.ClientSecret, userId);

    public static bool TryVerifyState(string state, out Guid userId)
    {
        foreach (var secret in TenantConfig.CandidateClientSecrets(TenantConfig.Microsoft))
            if (OAuthState.TryVerify(secret, state, out userId)) return true;
        userId = Guid.Empty;
        return false;
    }

    public static TokenResult ExchangeCodeForToken(string code)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = Config.ClientId,
            ["client_secret"] = Config.ClientSecret,
            ["code"] = code,

            ["redirect_uri"] = RedirectUri(),
            ["scope"] = DelegatedScopes,
            ["grant_type"] = "authorization_code",
        };

        return PostTokenRequest(form);
    }

    public static TokenResult RefreshToken(string refreshToken) => RefreshToken(refreshToken, DelegatedScopes);

    public static TokenResult RefreshToken(string refreshToken, string scopes)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = Config.ClientId,
            ["client_secret"] = Config.ClientSecret,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
            ["scope"] = scopes,
        };

        return PostTokenRequest(form);
    }

    private static readonly ConcurrentDictionary<Guid, CachedToken> _mailTokenCache = new ConcurrentDictionary<Guid, CachedToken>();

    internal static Func<AppUser, string> MailTokenOverride = null;

    internal static Func<AppUser, string> AccessTokenOverride = null;

    public static string GetMailAccessToken(AppDatabase db, AppUser user, out string error)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        error = null;
        if (MailTokenOverride != null)
            return MailTokenOverride(user);

        if (!IsConnected(user))
        {
            error = WhyNotConnected(user) ?? "the user has not connected Microsoft";
            return null;
        }

        TryFlushPendingRefreshToken(db, user);
        if (_mailTokenCache.TryGetValue(user.Id, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(1))
            return cached.AccessToken;

        var currentRefresh = CurrentRefreshToken(user);
        var result = RefreshToken(currentRefresh, $"offline_access {MailScopes}");
        if (!result.Success)
        {
            error = result.Error == "invalid_grant"
                ? $"Microsoft did not grant the mail permissions ({result.ErrorDescription?.Split('.').FirstOrDefault()?.Trim()}) - "
                  + "press Connect on the user's Microsoft tab again; if it still fails, an administrator has to consent to Mail.Send and Mail.ReadWrite in Azure"
                : $"Microsoft mail token refresh failed: {result.Message}";
            App.Log.Warning($"MicrosoftOAuthService.GetMailAccessToken({user.Email}): {error}");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(result.RefreshToken) && result.RefreshToken != currentRefresh)
            TryPersistRefreshToken(db, user, result.RefreshToken);

        _mailTokenCache[user.Id] = new CachedToken
        {
            AccessToken = result.AccessToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, result.ExpiresIn - 60)),
        };
        return result.AccessToken;
    }

    private static TokenResult PostTokenRequest(Dictionary<string, string> form)
    {
        try
        {
            var response = _http.PostAsync(
                $"https://login.microsoftonline.com/{Authority()}/oauth2/v2.0/token",
                new FormUrlEncodedContent(form)
            ).GetAwaiter().GetResult();

            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!response.IsSuccessStatusCode)
            {
                return new TokenResult
                {
                    Success = false,
                    Error = root.TryGetProperty("error", out var errEl) ? errEl.GetString() : "unknown_error",
                    ErrorDescription = root.TryGetProperty("error_description", out var errDescEl) ? errDescEl.GetString() : body,
                };
            }

            return new TokenResult
            {
                Success = true,
                AccessToken = root.GetProperty("access_token").GetString(),
                RefreshToken = root.TryGetProperty("refresh_token", out var rtEl) ? rtEl.GetString() : null,
                IdToken = root.TryGetProperty("id_token", out var idEl) ? idEl.GetString() : null,
                Scope = root.TryGetProperty("scope", out var scopeEl) ? scopeEl.GetString() : null,
                ExpiresIn = root.TryGetProperty("expires_in", out var expEl) ? expEl.GetInt32() : 3600,
            };
        }
        catch (Exception ex)
        {
            return new TokenResult { Success = false, Error = "exception", ErrorDescription = ex.Message };
        }
    }

    internal static string TryReadEmailFromIdToken(string idToken) =>
        OAuthState.TryReadEmailFromIdToken(idToken, "preferred_username", "email", "upn");

    public static ConnectResult CompleteAuthorization(AppDatabase db, AppUser user, string code)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (user == null) return ConnectResult.Fail(App.Translations.Integrations.UnknownUser);
        if (string.IsNullOrWhiteSpace(code)) return ConnectResult.Fail(App.Translations.Integrations.MicrosoftReturnedAuthorizationCode);
        if (!IsConfigured()) return ConnectResult.Fail(App.Translations.Integrations.MicrosoftinternalappConfiguredTenantidClientidClientsecret);

        var result = ExchangeCodeForToken(code);
        if (!result.Success)
        {
            _lastError[user.Id] = result.Message;
            App.Log.Warning($"MicrosoftOAuthService.CompleteAuthorization({user.Email}): code exchange failed: {result.Message} "
                + $"(authority={Authority()}, redirect_uri={RedirectUri()})");
            return ConnectResult.Fail(Texts.Format(App.Translations.Integrations.MicrosoftRefusedAuthorizationCode, result.Message));
        }

        if (string.IsNullOrWhiteSpace(result.RefreshToken))
        {

            _lastError[user.Id] = "no refresh token returned";
            App.Log.Warning($"MicrosoftOAuthService.CompleteAuthorization({user.Email}): no refresh token in the response "
                + $"(granted scope: '{result.Scope}').");
            return ConnectResult.Fail(App.Translations.Integrations.MicrosoftReturnedRefreshTokenOffline);
        }

        var signedInAs = TryReadEmailFromIdToken(result.IdToken);
        if (!string.IsNullOrWhiteSpace(signedInAs))
        {
            if (string.IsNullOrWhiteSpace(user.MicrosoftEmail))
                user.MicrosoftEmail = signedInAs;
            else if (!string.Equals(user.MicrosoftEmail.Trim(), signedInAs, StringComparison.OrdinalIgnoreCase))
                App.Log.Warning($"MicrosoftOAuthService.CompleteAuthorization: user '{user.Email}' connected the mailbox "
                    + $"'{signedInAs}' but MicrosoftEmail says '{user.MicrosoftEmail}' - the token is for '{signedInAs}'.");
        }

        if (GoogleOAuthService.IsConnected(user))
        {
            App.Log.Info($"MicrosoftOAuthService: user '{user.Email}' connected Microsoft, their Google calendar is disconnected (one calendar per user).");
            GoogleOAuthService.Disconnect(db, user);
        }

        user.MicrosoftRefreshToken = result.RefreshToken;
        user.MicrosoftUseDelegatedPermissions = true;
        user.MicrosoftPersonalAccessToken = "";

        user.MicrosoftCalendarDeltaLink = "";

        user.CreateOutlookEvents = true;
        db.SaveChanges();

        InvalidateCache(user.Id);
        _tokenCache[user.Id] = new CachedToken
        {
            AccessToken = result.AccessToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, result.ExpiresIn - 60)),
        };
        _lastError.TryRemove(user.Id, out _);

        App.Log.Info($"MicrosoftOAuthService: user '{user.Email}' connected the Microsoft calendar as '{user.MicrosoftEmail}' "
            + $"(scope: '{result.Scope}').");
        return ConnectResult.Ok(Texts.Format(App.Translations.Integrations.MicrosoftConnectedAs, user.MicrosoftEmail));
    }

    public static void Disconnect(AppDatabase db, AppUser user)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (user == null) return;

        user.MicrosoftRefreshToken = "";
        user.MicrosoftPersonalAccessToken = "";
        user.MicrosoftCalendarDeltaLink = "";
        user.MicrosoftUseDelegatedPermissions = false;
        user.CreateOutlookEvents = false;
        db.SaveChanges();

        InvalidateCache(user.Id);
        _lastError.TryRemove(user.Id, out _);
        App.Log.Info($"MicrosoftOAuthService: user '{user.Email}' disconnected the Microsoft calendar.");
    }

    public static string GetValidAccessToken(AppDatabase db, AppUser user)
    {
        using var tenantScope = TenantRun.ForUser(db, user);
        if (!IsConnected(user))
            return null;

        if (AccessTokenOverride != null)
            return AccessTokenOverride(user);

        TryFlushPendingRefreshToken(db, user);
        if (_tokenCache.TryGetValue(user.Id, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(1))
            return cached.AccessToken;

        var currentRefresh = CurrentRefreshToken(user);
        var result = RefreshToken(currentRefresh);

        if (!result.Success)
        {
            if (result.Error == "invalid_grant")
            {

                _lastError[user.Id] = result.ErrorDescription?.Split('.').FirstOrDefault()?.Trim() ?? "invalid_grant";
                App.Log.Warning($"Microsoft OAuth refresh token of user '{user.Email}' is no longer valid (invalid_grant: "
                    + $"{result.ErrorDescription}) - they have to connect their Microsoft calendar again.");
                try
                {
                    user.MicrosoftRefreshToken = "";
                    user.MicrosoftUseDelegatedPermissions = false;
                    db.SaveChanges();
                }
                catch (InvalidOperationException)
                {

                }
                InvalidateCache(user.Id);
            }
            else
            {

                App.Log.Warning($"Microsoft OAuth token refresh failed for '{user.Email}': {result.Message}");
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(result.RefreshToken) && result.RefreshToken != currentRefresh)
            TryPersistRefreshToken(db, user, result.RefreshToken);

        var cachedToken = new CachedToken
        {
            AccessToken = result.AccessToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, result.ExpiresIn - 60)),
        };
        _tokenCache[user.Id] = cachedToken;
        _lastError.TryRemove(user.Id, out _);

        return cachedToken.AccessToken;
    }

    public static void InvalidateCache(Guid userId)
    {
        _tokenCache.TryRemove(userId, out _);
        _mailTokenCache.TryRemove(userId, out _);
        _pendingRefreshToken.TryRemove(userId, out _);
    }

    public static string ReadQueryParam(Jetveo.Runtime.Api.Services.IHttpRequest request, string name) =>
        OAuthState.ReadQueryParam(request, name);

    public static Dictionary<string, string> ParseCallbackUrl(string pastedUrl) => OAuthState.ParseCallbackUrl(pastedUrl);

    public static Dictionary<string, string> ParseFormBody(string body) => OAuthState.ParseFormBody(body);
}
