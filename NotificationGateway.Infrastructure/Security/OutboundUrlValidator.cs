using System.Net;
using System.Net.Sockets;

namespace NotificationGateway.Infrastructure.Security;

/// <summary>
/// Shared outbound HTTP destination policy to prevent SSRF, redirect bypasses, and DNS rebinding.
/// </summary>
public static class OutboundUrlValidator
{
    public static async Task<(bool IsSafe, string? Reason)> ValidateTargetUrlAsync(
        string url,
        bool allowLocalTestDestination = false,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return (false, "Invalid destination URL.");

        var isLoopbackHost = uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            if (!(allowLocalTestDestination && uri.Scheme == Uri.UriSchemeHttp && isLoopbackHost))
                return (false, "Only HTTPS destination URLs are allowed.");
        }

        if (isLoopbackHost)
        {
            if (allowLocalTestDestination)
                return (true, null);

            return (false, "Localhost/loopback destinations are blocked.");
        }

        if (IPAddress.TryParse(uri.Host, out var literalIp))
        {
            if (IsPrivateOrReservedIp(literalIp))
                return (false, $"Destination IP '{literalIp}' is blocked (private/loopback/link-local).");
            return (true, null);
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            if (addresses.Length == 0)
                return (false, "Unable to resolve destination host.");

            foreach (var ip in addresses)
            {
                if (IsPrivateOrReservedIp(ip))
                    return (false, $"Resolved IP '{ip}' is blocked (private/loopback/link-local).");
            }
        }
        catch (SocketException)
        {
            return (false, "Failed to resolve destination hostname.");
        }

        return (true, null);
    }

    public static bool IsPrivateOrReservedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10                                        // 10.0.0.0/8 (RFC 1918)
                || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) // 100.64.0.0/10 (Carrier-grade NAT / Shared Address Space, RFC 6598)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) // 172.16.0.0/12 (RFC 1918)
                || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0)   // 192.0.0.0/24 (IETF Protocol Assignments)
                || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2)   // 192.0.2.0/24 (TEST-NET-1 Documentation)
                || (bytes[0] == 192 && bytes[1] == 168)                  // 192.168.0.0/16 (RFC 1918)
                || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) // 198.18.0.0/15 (Benchmarking)
                || (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) // 198.51.100.0/24 (TEST-NET-2 Documentation)
                || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) // 203.0.113.0/24 (TEST-NET-3 Documentation)
                || (bytes[0] == 169 && bytes[1] == 254)                  // 169.254.0.0/16 (link-local / cloud metadata)
                || bytes[0] == 127                                       // 127.0.0.0/8 (loopback)
                || bytes[0] == 0                                         // 0.0.0.0/8 ("This" network)
                || (bytes[0] >= 224);                                    // 224.0.0.0/4+ (Multicast & reserved)
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // ::/128 (unspecified), ::1/128 (loopback, handled above), ::ffff:0:0/96 (handled via MapToIPv4 above),
            // 2001:db8::/32 (documentation), fe80::/10 (link-local), fc00::/7 (ULA), ff00::/8 (multicast), fec0::/10 (site-local)
            bool isDocPrefix = bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8;
            return ip.IsIPv6LinkLocal
                || ip.IsIPv6Multicast
                || ip.IsIPv6SiteLocal
                || isDocPrefix
                || (bytes[0] & 0xFE) == 0xFC; // fc00::/7 Unique Local Address
        }

        return true;
    }

    /// <summary>
    /// Creates a SocketsHttpHandler that disables automatic redirects and pins DNS resolution
    /// at socket connect time to prevent DNS rebinding (TOCTOU) attacks.
    /// </summary>
    public static SocketsHttpHandler CreateSafeSocketsHttpHandler(bool allowLocalTestDestination = false)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;
                var isLoopbackHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literal))
                {
                    addresses = [literal];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                }

                if (addresses.Length == 0)
                    throw new HttpRequestException($"Unable to resolve host '{host}'.");

                foreach (var addr in addresses)
                {
                    if (IsPrivateOrReservedIp(addr) && !(allowLocalTestDestination && (isLoopbackHost || IPAddress.IsLoopback(addr))))
                    {
                        throw new HttpRequestException($"SSRF protection blocked connection to private/reserved IP '{addr}'.");
                    }
                }

                var targetIp = addresses[0];
                var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };

                try
                {
                    await socket.ConnectAsync(new IPEndPoint(targetIp, port), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }
}
