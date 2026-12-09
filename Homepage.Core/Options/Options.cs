using System.Net;

namespace Homepage.Options;

/// <summary>Kestrel and reverse-proxy settings (section <c>Site</c>).</summary>
public sealed class SiteOptions
{
    public const string Section = "Site";
    /// <summary>Kestrel URLs, ';'-separated. install.sh writes http://127.0.0.1:5080 (behind a proxy) or https://0.0.0.0:443.</summary>
    public string Urls { get; set; } = "http://127.0.0.1:5080";
    public string Certificate { get; set; } = "";
    public string CertificateKey { get; set; } = "";
    public ForwardedHeadersSettings ForwardedHeaders { get; set; } = new();
    /// <summary>Take the visitor's address from Cloudflare's CF-Connecting-IP on requests from Cloudflare's networks.</summary>
    public bool Cloudflare { get; set; } = true;
    /// <summary>
    /// A Cloudflare Tunnel (cloudflared) on this machine is the only way in: CF-Connecting-IP is also taken from requests
    /// from this machine. Never with a proxy on this machine that the internet can reach directly: it would pass on a
    /// made-up header.
    /// </summary>
    public bool CloudflareTunnel { get; set; }
    /// <summary>Networks to treat as Cloudflare in addition to the built-in list (CIDR).</summary>
    public List<string> CloudflareNetworks { get; set; } = [];
}

public sealed class ForwardedHeadersSettings
{
    public bool Enabled { get; set; }
    public List<string> KnownProxies { get; set; } = [];
    public List<string> KnownNetworks { get; set; } = [];
}

/// <summary>Folders (section <c>Paths</c>). Only <see cref="Data"/> is writable for the service.</summary>
public sealed class PathsOptions
{
    public const string Section = "Paths";
    public string Data { get; set; } = "/opt/homepage/data";
    public string Backups { get; set; } = "/opt/homepage/backups";

    public string MediaDirectory => Path.Combine(Data, "media");
    public string DataProtectionDirectory => Path.Combine(Data, "keys", "dataprotection");
    public string UpdatesDirectory => Path.Combine(Data, "updates");
}

/// <summary>Self-update from GitHub releases (section <c>Updates</c>). A blank repository turns updates off.</summary>
public sealed class UpdatesOptions
{
    public const string Section = "Updates";
    public string GitHubRepository { get; set; } = "";
    public string Channel { get; set; } = "stable";
    public int CheckIntervalHours { get; set; } = 24;
    public string GitHubToken { get; set; } = "";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(GitHubRepository);
}

public static class ForwardedHeadersParsing
{
    public static IPAddress ParseProxy(string value) =>
        IPAddress.TryParse(value.Trim(), out var ip)
            ? ip
            : throw new InvalidOperationException($"Site:ForwardedHeaders:KnownProxies: '{value}' is not an IP address.");

    public static System.Net.IPNetwork ParseNetwork(string value) =>
        System.Net.IPNetwork.TryParse(value.Trim(), out var net)
            ? net
            : throw new InvalidOperationException($"Site:ForwardedHeaders:KnownNetworks: '{value}' is not a CIDR network.");
}

/// <summary>
/// Cloudflare Turnstile (section <c>Turnstile</c>): a check that a person, not a script, sends a form. On when both keys
/// are set; each place can be turned off on its own.
/// </summary>
public sealed class TurnstileOptions
{
    public const string Section = "Turnstile";
    public string SiteKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    /// <summary>Forms made under Forms (the Form block).</summary>
    public bool Forms { get; set; } = true;
    /// <summary>The Newsletter sign-up block.</summary>
    public bool Subscribe { get; set; } = true;
    /// <summary>The admin sign-in page.</summary>
    public bool SignIn { get; set; } = true;
    /// <summary>
    /// <c>interaction-only</c> (default): the check runs unseen and shows only when Cloudflare wants the visitor to
    /// click (it suspects a bot). <c>always</c>: the box is always shown.
    /// </summary>
    public string Appearance { get; set; } = "interaction-only";

    public bool Configured => !string.IsNullOrWhiteSpace(SiteKey) && !string.IsNullOrWhiteSpace(SecretKey);
}
