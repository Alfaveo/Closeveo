namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public static class TenantSecrets
{
    public const string Version = "jvs1";

    public sealed class SecretsUnavailableException : BusinessException
    {
        public SecretsUnavailableException(string message) : base(message) { }
    }

    public static IReadOnlyDictionary<string, string> Read(TenantModule row)
    {
        if (row == null || string.IsNullOrWhiteSpace(row.Secrets))
            return new Dictionary<string, string>();
        try
        {
            return Decrypt(row.Secrets, Aad(row));
        }
        catch (Exception ex)
        {
            if (Warned.TryAdd(row.Id, 0))
                App.Log.Warning($"TenantSecrets: the secrets of {row.Tenant?.Code}/{row.Partner?.Code} cannot be read with this instance's key ({ex.Message}) - the integration counts as not configured.");
            return new Dictionary<string, string>();
        }
    }

    public static string Get(TenantModule row, string name)
        => Read(row).TryGetValue(name ?? "", out var v) ? v : "";

    public static void Set(TenantModule row, string name, string value)
    {
        if (row == null) throw new BusinessException(App.Translations.Tenancy.ThereIntegrationStoreSecret);
        if (string.IsNullOrWhiteSpace(name)) throw new BusinessException(App.Translations.Tenancy.NameSecret);
        var all = new Dictionary<string, string>(Read(row));
        if (string.IsNullOrEmpty(value)) all.Remove(name.Trim());
        else all[name.Trim()] = value;
        row.Secrets = all.Count == 0 ? "" : Encrypt(all, Aad(row));
        row.SecretsUpdatedAt = DateTime.Now;
    }

    public static string Summary(TenantModule row)
    {
        var all = Read(row);
        if (all.Count == 0)
            return string.IsNullOrWhiteSpace(row?.Secrets) ? "no secrets" : "secrets present but not readable with this instance's key";
        var parts = all.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} ••••{Tail(kv.Value)}");
        var when = row.SecretsUpdatedAt.HasValue ? $" (changed {row.SecretsUpdatedAt.Value:yyyy-MM-dd HH:mm})" : "";
        return string.Join(", ", parts) + when;
    }

    public static int ReEncryptAll(AppDatabase db)
    {
        var count = 0;
        foreach (var row in db.TenantModuleSet.Where(r => r.Secrets != null && r.Secrets != "").ToList())
        {
            var aad = Aad(row);
            Dictionary<string, string> values;
            try { values = Decrypt(row.Secrets, aad); }
            catch (Exception ex) { App.Log.Warning($"TenantSecrets: {row.Tenant?.Code}/{row.Partner?.Code} skipped ({ex.Message})."); continue; }
            var again = Encrypt(values, aad);
            if (again == row.Secrets) continue;
            row.Secrets = again;
            count++;
        }
        if (count > 0) db.SaveChanges();
        return count;
    }

    public static string Encrypt(IReadOnlyDictionary<string, string> values, string aad)
    {
        var key = Key(InstanceConfig.SecretsKey, "SecretsKey");
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
            gcm.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(aad ?? ""));
        return string.Join(":", Version, KeyId(key), B64(nonce), B64(cipher.Concat(tag).ToArray()));
    }

    public static Dictionary<string, string> Decrypt(string envelope, string aad)
    {
        var parts = (envelope ?? "").Split(':');
        if (parts.Length != 4 || parts[0] != Version)
            throw new SecretsUnavailableException("not an encrypted secrets envelope");
        var key = KeyFor(parts[1]);
        var nonce = UnB64(parts[2]);
        var data = UnB64(parts[3]);
        if (data.Length < 16) throw new SecretsUnavailableException("truncated envelope");
        var cipher = data.Take(data.Length - 16).ToArray();
        var tag = data.Skip(data.Length - 16).ToArray();
        var plain = new byte[cipher.Length];
        using (var gcm = new AesGcm(key, 16))
            gcm.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(aad ?? ""));
        return JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(plain)) ?? new Dictionary<string, string>();
    }

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static bool HasKey => TryKey(InstanceConfig.SecretsKey) != null;

    private static string Aad(TenantModule row) => $"{row.Tenant?.Id}|{row.Id}|{row.Partner?.Code}";

    private static byte[] KeyFor(string keyId)
    {
        var current = TryKey(InstanceConfig.SecretsKey);
        if (current != null && KeyId(current) == keyId) return current;
        var previous = TryKey(InstanceConfig.SecretsKeyPrevious);
        if (previous != null && KeyId(previous) == keyId) return previous;
        throw new SecretsUnavailableException("written with another instance key");
    }

    private static byte[] Key(string base64, string what)
        => TryKey(base64) ?? throw new SecretsUnavailableException($"Feature Tenancy.{what} is not set (a base64 32-byte key) - secrets cannot be stored.");

    private static byte[] TryKey(string base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            var k = Convert.FromBase64String(base64.Trim());
            return k.Length == 32 ? k : null;
        }
        catch (FormatException) { return null; }
    }

    private static string KeyId(byte[] key)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(key)).Substring(0, 8).ToLowerInvariant();
    }

    private static string Tail(string v) => string.IsNullOrEmpty(v) ? "" : v.Length <= 4 ? new string('•', v.Length) : v.Substring(v.Length - 4);

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] UnB64(string s)
    {
        var t = (s ?? "").Replace('-', '+').Replace('_', '/');
        switch (t.Length % 4) { case 2: t += "=="; break; case 3: t += "="; break; }
        return Convert.FromBase64String(t);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> Warned = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();
}
