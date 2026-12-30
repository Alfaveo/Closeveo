namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

public static class OAuthState
{
    public const int StateValidMinutes = 10;

    public static string InstanceBaseUrl() => (App.Urls.HomePage.Generate() ?? "").TrimEnd('/');

    public static string Sign(string secret, Guid userId) => Sign(secret, userId, DateTimeOffset.UtcNow, InstanceBaseUrl());

    internal static string Sign(string secret, Guid userId, DateTimeOffset issuedAt, string instanceUrl)
    {
        var raw = $"{userId:D}|{issuedAt.ToUnixTimeSeconds()}|{instanceUrl}";
        var rawBytes = Encoding.UTF8.GetBytes(raw);
        return $"{Base64UrlEncode(rawBytes)}.{Base64UrlEncode(ComputeSignature(secret, rawBytes))}";
    }

    public static bool TryVerify(string secret, string state, out Guid userId) => TryVerify(secret, state, DateTimeOffset.UtcNow, out userId);

    internal static bool TryVerify(string secret, string state, DateTimeOffset now, out Guid userId)
    {
        userId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(state))
            return false;

        var parts = state.Split('.');
        if (parts.Length != 2)
            return false;

        byte[] rawBytes, signature;
        try
        {
            rawBytes = Base64UrlDecode(parts[0]);
            signature = Base64UrlDecode(parts[1]);
        }
        catch
        {
            return false;
        }

        var expected = ComputeSignature(secret, rawBytes);
        if (expected.Length != signature.Length
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, signature))
            return false;

        var segments = Encoding.UTF8.GetString(rawBytes).Split('|');

        if (segments.Length != 2 && segments.Length != 3)
            return false;
        if (!Guid.TryParse(segments[0], out var parsedUserId))
            return false;
        if (!long.TryParse(segments[1], out var timestamp))
            return false;
        if (DateTimeOffset.FromUnixTimeSeconds(timestamp).AddMinutes(StateValidMinutes) < now)
            return false;

        userId = parsedUserId;
        return true;
    }

    private static byte[] ComputeSignature(string secret, byte[] data)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret ?? ""));
        return hmac.ComputeHash(data);
    }

    public static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }

    public static string TryReadEmailFromIdToken(string idToken, params string[] claims)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return null;
        var parts = idToken.Split('.');
        if (parts.Length < 2) return null;
        if (claims == null || claims.Length == 0) claims = new[] { "preferred_username", "email", "upn" };

        try
        {
            using var doc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            var root = doc.RootElement;
            foreach (var claim in claims)
            {
                if (root.TryGetProperty(claim, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var value = el.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && value.Contains('@'))
                        return value.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            App.Log.Warning($"OAuthState: could not read the id_token payload: {ex.Message}");
        }

        return null;
    }

    public static string ReadQueryParam(Jetveo.Runtime.Api.Services.IHttpRequest request, string name)
    {
        var actual = request.QueryParams.Names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        return actual == null ? null : request.QueryParams[actual];
    }

    public static Dictionary<string, string> ReadCallbackParameters(Jetveo.Runtime.Api.Services.IHttpRequest request)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var state = ReadQueryParam(request, "state");
        if (!string.IsNullOrWhiteSpace(state))
        {
            foreach (var name in new[] { "state", "code", "error", "error_description" })
                result[name] = ReadQueryParam(request, name);
            return result;
        }

        string body = null;
        try { body = request.Body.AsString(); } catch { }
        return ParseFormBody(body);
    }

    public static Dictionary<string, string> ParseCallbackUrl(string pastedUrl)
    {
        var text = (pastedUrl ?? "").Trim();
        if (text.Length == 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var hash = text.IndexOf('#');
        var question = text.IndexOf('?');
        string parameters;
        if (hash >= 0) parameters = text.Substring(hash + 1);
        else if (question >= 0) parameters = text.Substring(question + 1);
        else parameters = text;

        return ParseFormBody(parameters);
    }

    public static Dictionary<string, string> ParseFormBody(string body)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body)) return result;

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((idx < 0 ? pair : pair.Substring(0, idx)).Replace('+', ' '));
            var value = idx < 0 ? "" : Uri.UnescapeDataString(pair.Substring(idx + 1).Replace('+', ' '));
            result[key] = value;
        }
        return result;
    }
}

public sealed class OAuthTokenResult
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

    public static OAuthTokenResult Parse(bool httpSuccess, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = doc.RootElement;
            string Str(string name) => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

            if (!httpSuccess || root.TryGetProperty("error", out _))
            {
                return new OAuthTokenResult
                {
                    Success = false,
                    Error = Str("error") ?? "unknown_error",
                    ErrorDescription = Str("error_description") ?? body,
                };
            }

            var access = Str("access_token");
            if (string.IsNullOrWhiteSpace(access))
                return new OAuthTokenResult { Success = false, Error = "no_access_token", ErrorDescription = "The token endpoint returned no access_token." };

            return new OAuthTokenResult
            {
                Success = true,
                AccessToken = access,
                RefreshToken = Str("refresh_token"),
                IdToken = Str("id_token"),
                Scope = Str("scope"),
                ExpiresIn = root.TryGetProperty("expires_in", out var exp) && exp.ValueKind == JsonValueKind.Number ? exp.GetInt32() : 3600,
            };
        }
        catch (Exception ex)
        {
            return new OAuthTokenResult { Success = false, Error = "unparseable_response", ErrorDescription = ex.Message };
        }
    }
}

public sealed class OAuthConnectResult
{
    public bool Success;
    public string Message;
    public static OAuthConnectResult Ok(string message) => new OAuthConnectResult { Success = true, Message = message };
    public static OAuthConnectResult Fail(string message) => new OAuthConnectResult { Success = false, Message = message };
}
