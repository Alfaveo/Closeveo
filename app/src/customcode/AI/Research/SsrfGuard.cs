namespace Closeveo;

using System.Net;
using System.Net.Sockets;

public static class SsrfGuard
{
    private static readonly string[] BlockedHostSuffixes = { ".localhost", ".local", ".internal", ".lan", ".home", ".corp", ".intranet" };

    public static bool IsAllowedUrl(string url, out Uri uri, out string reason)
    {
        uri = null;
        reason = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri))
        {
            reason = "not an absolute URL";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            reason = $"scheme '{uri.Scheme}' is not allowed (http and https only)";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "credentials in the URL are not allowed";
            return false;
        }
        if (!uri.IsDefaultPort && uri.Port != 80 && uri.Port != 443)
        {
            reason = $"port {uri.Port} is not allowed (80 and 443 only)";
            return false;
        }
        var host = uri.IdnHost?.TrimEnd('.').ToLowerInvariant() ?? "";
        if (host.Length == 0 || host == "localhost" || (!host.Contains('.') && uri.HostNameType == UriHostNameType.Dns)
            || BlockedHostSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal)))
        {
            reason = $"host '{uri.Host}' is not a public name";
            return false;
        }
        if ((uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6)
            && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && !IsPublicAddress(ip))
        {
            reason = $"address {ip} is not public";
            return false;
        }
        return true;
    }

    public static bool IsPublicAddress(IPAddress ip)
    {
        if (ip == null)
            return false;
        if (ip.IsIPv4MappedToIPv6)
            return IsPublicAddress(ip.MapToIPv4());

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return false;
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            if (b[0] >= 224) return false;
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any)) return false;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false;
            if (b[0] == 0x20 && b[1] == 0x02)
                return IsPublicAddress(new IPAddress(new[] { b[2], b[3], b[4], b[5] }));
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
                return IsPublicAddress(new IPAddress(new[] { b[12], b[13], b[14], b[15] }));
            if (b.Take(10).All(x => x == 0) && b[10] == 0 && b[11] == 0)
                return false;
            return true;
        }
        return false;
    }
}
