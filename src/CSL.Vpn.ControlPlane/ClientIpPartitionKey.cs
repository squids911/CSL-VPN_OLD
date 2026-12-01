using System.Net;

namespace CSL.Vpn.ControlPlane;

/// <summary>
/// Derives the client partition for rate limiting. Forwarded headers are
/// untrusted unless the TCP peer is the explicitly configured reverse proxy.
/// </summary>
public static class ClientIpPartitionKey
{
    public static string Get(HttpContext context, string? trustedProxyIp)
    {
        var remoteIp = Normalize(context.Connection.RemoteIpAddress);
        var trustedProxy = Normalize(IPAddress.TryParse(trustedProxyIp, out var parsedProxy)
            ? parsedProxy
            : null);

        if (remoteIp is not null && trustedProxy is not null && remoteIp.Equals(trustedProxy))
        {
            var forwardedFor = context.Request.Headers["X-Forwarded-For"].ToString();
            var lastHop = forwardedFor.Split(',', StringSplitOptions.TrimEntries).LastOrDefault();
            if (IPAddress.TryParse(lastHop, out var clientIp))
            {
                return clientIp.ToString();
            }
        }

        return remoteIp?.ToString() ?? "unknown";
    }

    private static IPAddress? Normalize(IPAddress? address) =>
        address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
}
