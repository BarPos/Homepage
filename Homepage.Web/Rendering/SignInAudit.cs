using System.Globalization;
using Homepage.Analytics;
using Homepage.Common;

namespace Homepage.Web.Rendering;

/// <summary>The details of sign-in entries in the audit log: why it failed, how close the network is to a block, where from.</summary>
public sealed class SignInAudit(IAuditLog audit, SignInLimiter limiter, CountryLookup countries)
{
    /// <summary>Country and browser of the request, e.g. "Poland · Chrome on Windows", or the raw agent of a script.</summary>
    public string Client(HttpContext http)
    {
        var ua = new string(http.Request.Headers.UserAgent.ToString().Where(c => !char.IsControl(c)).Take(200).ToArray());
        string agent;
        if (ua.Length == 0) agent = "no browser name";
        else if (UserAgents.IsBot(ua)) agent = $"script or bot: {ua}";
        else { var (browser, os) = UserAgents.Parse(ua); agent = $"{browser} on {os}"; }
        var country = countries.Find(http.Connection.RemoteIpAddress) is { Length: > 0 } c ? AnalyticsFormat.CountryName(c) + " · " : "";
        return country + agent;
    }

    /// <summary>A wrong password, unknown name, invalid account or wrong two-factor code.</summary>
    public Task FailedAsync(HttpContext http, string actor, string userId, string account, string reason)
    {
        var (forAccount, fromNetwork) = limiter.Failures(account, http.Connection.RemoteIpAddress);
        var details = $"{reason}. Failure {forAccount} of {SignInLimiter.PerAccountAndNetwork} for this account and {fromNetwork} of " +
                      $"{SignInLimiter.PerNetwork} from this network in 15 minutes; then the network is blocked. {Client(http)}";
        return audit.WriteAsync(actor, "signin.failed", "User", userId, details, AuditRequestInfo.Normalize(http.Connection.RemoteIpAddress));
    }

    /// <summary>
    /// A refused attempt. A new block is always written; attempts during a block only the 1st, 10th, 100th, … time,
    /// so a script hammering away cannot flood the log.
    /// </summary>
    public Task RefusedAsync(HttpContext http, SignInLimiter.Refusal r)
    {
        var ip = AuditRequestInfo.Normalize(http.Connection.RemoteIpAddress);
        var until = r.Until.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
        if (r.Level == 0)
            return audit.WriteAsync("(sign-in)", "signin.limited", "User", "",
                $"Refused: this account had {SignInLimiter.PerAccount} failed sign-ins from many networks in 15 minutes; it can be tried again after {until}. {Client(http)}", ip);
        var length = Length(SignInLimiter.BlockSteps[r.Level - 1]);
        if (r.Started)
            return audit.WriteAsync("(sign-in)", "signin.blocked", "Network", r.Network,
                $"Network {r.Network} blocked for {length} (block {r.Level} of {SignInLimiter.BlockSteps.Length}; each new block is longer), until {until}, " +
                $"after too many failed sign-ins. {Client(http)}", ip);
        if (r.Refused is not (2 or 10 or 100 or 1000 or 10000)) return Task.CompletedTask;
        return audit.WriteAsync("(sign-in)", "signin.refused", "Network", r.Network,
            $"{r.Refused - 1} sign-in {(r.Refused == 2 ? "attempt" : "attempts")} refused while the network is blocked (block {r.Level}, until {until}). {Client(http)}", ip);
    }

    public static string Length(TimeSpan t) =>
        t.TotalDays >= 2 ? $"{t.TotalDays:0} days" : t.TotalDays >= 1 ? "1 day" : t.TotalHours >= 2 ? $"{t.TotalHours:0} hours" : t.TotalHours >= 1 ? "1 hour" : $"{t.TotalMinutes:0} minutes";
}
