namespace Closeveo;

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

public static class ApiAuth
{
    public const string Header = "jv-api-key";
    public const string TokenPrefix = "jvt_";
    private const string Alphabet = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static bool LooksLikeToken(string key) => (key ?? "").StartsWith(TokenPrefix, StringComparison.Ordinal);

    public static string Hash(string token)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(token ?? ""));
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    public static ApiToken Find(AppDatabase db, string token, ApiTokenType type)
    {
        if (db == null || !LooksLikeToken(token))
            return null;
        var hash = Hash(token.Trim());
        var row = db.ApiTokenSet.FirstOrDefault(t => t.Hash == hash);
        if (row == null || !row.Active || row.RevokedAt.HasValue || row.Tenant == null || !row.Tenant.Active)
            return null;
        if (type != null && (row.Type == null || row.Type.Id != type.Id))
            return null;
        return row;
    }

    public static Tenant Authenticate(AppDatabase db, string token, ApiTokenType type) => Find(db, token, type)?.Tenant;

    public static string Issue(AppDatabase db, Tenant tenant, ApiTokenType type, string name)
    {
        if (tenant == null)
            throw new BusinessException(App.Translations.Tenancy.TokenBelongsTenantChooseOne);
        var prefix = Random(8);
        var token = TokenPrefix + prefix + "_" + Random(32);
        db.ApiTokenSet.Add(new ApiToken
        {
            Tenant = tenant,
            Type = type ?? ApiTokenType.PARTNER,
            Name = string.IsNullOrWhiteSpace(name) ? $"{tenant.Code} {(type ?? ApiTokenType.PARTNER).Code}" : name.Trim(),
            Hash = Hash(token),
            Prefix = prefix,
            Active = true,
        });
        db.SaveChanges();
        return token;
    }

    public static void Revoke(AppDatabase db, ApiToken token)
    {
        if (token == null) return;
        token.Active = false;
        token.RevokedAt = DateTime.Now;
        db.SaveChanges();
    }

    public static BusinessUser PartnerUser(IHttpRequest request, AppDatabase db, BusinessUser technicalUser)
    {
        var key = HeaderValue(request);
        return PartnerUser(db, key, technicalUser);
    }

    public static BusinessUser PartnerUser(AppDatabase db, string key, BusinessUser technicalUser)
    {
        if (string.IsNullOrWhiteSpace(key) || technicalUser == null)
            return null;
        var row = Find(db, key.Trim(), ApiTokenType.PARTNER);
        if (row == null)
            return null;
        TouchLastUsed(db, row);
        return technicalUser.WithPayload(new TenantPayload(row.Tenant.Id, row.Tenant.Code, row.Id));
    }

    public static string HeaderValue(IHttpRequest request)
    {
        var name = request?.Headers?.Names?.FirstOrDefault(n => string.Equals(n, Header, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrEmpty(name) ? null : request.Headers[name];
    }

    private static void TouchLastUsed(AppDatabase db, ApiToken row)
    {
        try
        {

            if (row.LastUsedAt.HasValue && (DateTime.Now - row.LastUsedAt.Value).TotalMinutes < 1)
                return;
            row.LastUsedAt = DateTime.Now;
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ApiAuth: could not record the last use of token {row.Prefix}: {ex.Message}");
        }
    }

    private static string Random(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        var chars = new char[length];
        for (var i = 0; i < length; i++) chars[i] = Alphabet[bytes[i] % Alphabet.Length];
        return new string(chars);
    }
}
