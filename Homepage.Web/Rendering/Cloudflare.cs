using System.Net;

namespace Homepage.Web.Rendering;

/// <summary>
/// Running behind Cloudflare's proxy. Requests reach the server from Cloudflare's addresses, so without this every
/// visitor of one Cloudflare data center would share an address: sign-in limits would block them together and the audit
/// log would show Cloudflare. Cloudflare sends the visitor's address in <c>CF-Connecting-IP</c>; it is used only when the
/// request really comes from Cloudflare's published networks (directly, or through a proxy on this server that the
/// forwarded-headers settings trust), so nobody else can set it.
/// </summary>
public static class Cloudflare
{
    /// <summary>https://www.cloudflare.com/ips/ (they change rarely; <c>Site:CloudflareNetworks</c> adds more).</summary>
    public static readonly IReadOnlyList<string> PublishedNetworks =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18",
        "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13",
        "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32",
    ];

    public static List<IPNetwork> Networks(IEnumerable<string> extra) =>
        PublishedNetworks.Concat(extra.Where(n => !string.IsNullOrWhiteSpace(n)))
            .Select(n => IPNetwork.TryParse(n.Trim(), out var net) ? net
                : throw new InvalidOperationException($"Site:CloudflareNetworks: '{n}' is not a CIDR network."))
            .ToList();

    public static bool IsCloudflare(IPAddress? ip, IReadOnlyList<IPNetwork> networks)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var n in networks) if (n.Contains(ip)) return true;
        return false;
    }

    /// <summary>
    /// Replaces the client address with the visitor's from <c>CF-Connecting-IP</c> when the request comes from
    /// Cloudflare, or, with <paramref name="tunnel"/>, from this machine (cloudflared of a Cloudflare Tunnel). Returns
    /// whether it did.
    /// </summary>
    public static bool Apply(HttpContext ctx, IReadOnlyList<IPNetwork> networks, bool tunnel)
    {
        var peer = ctx.Connection.RemoteIpAddress;
        var fromCloudflare = IsCloudflare(peer, networks) || (tunnel && peer is not null && IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer));
        if (!fromCloudflare) return false;
        // One address only: Cloudflare sends exactly one, so anything else (a list, a port, junk) is not Cloudflare's.
        if (!IPAddress.TryParse(ctx.Request.Headers["CF-Connecting-IP"].ToString().Trim(), out var visitor)) return false;
        ctx.Connection.RemoteIpAddress = visitor.IsIPv4MappedToIPv6 ? visitor.MapToIPv4() : visitor;
        return true;
    }

    /// <summary>Runs <see cref="Apply"/> on every request; call it after UseForwardedHeaders and before everything else.</summary>
    public static void UseCloudflareClientAddress(this IApplicationBuilder app, IReadOnlyList<IPNetwork> networks, bool tunnel) =>
        app.Use(async (ctx, next) =>
        {
            Apply(ctx, networks, tunnel);
            await next();
        });
}
