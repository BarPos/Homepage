using System.Net;

namespace Homepage.Web.Rendering;

/// <summary>
/// How often visitors may send a form or sign up for a list (on top of 10 requests a minute per network for all of
/// /hp/forms and /hp/mail). Counted per network (IPv6 per /64) and form or list:
/// <list type="bullet">
/// <item>a form: 3 answers in 10 minutes, 10 a day;</item>
/// <item>a sign-up: 3 in 10 minutes, 10 a day per network, and 3 a day per email address, so nobody can flood an
/// address with confirmation emails.</item>
/// </list>
/// Only accepted submissions count (not ones with mistakes). Kept in memory: a restart starts again.
/// </summary>
public sealed class SubmitLimiter(TimeProvider time)
{
    public const int PerTenMinutes = 3, PerDay = 10, PerAddressPerDay = 3;
    private static readonly TimeSpan Short = TimeSpan.FromMinutes(10), Day = TimeSpan.FromDays(1);

    private readonly Dictionary<string, List<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Counts an answer to a form; false when the network has sent this form too often.</summary>
    public bool TryForm(int formId, IPAddress? ip) => TryTake([($"f|{formId}|{SignInLimiter.Network(ip)}", PerTenMinutes, PerDay)]);

    /// <summary>Counts a sign-up; false when the network or the address has signed up too often.</summary>
    public bool TrySubscribe(int listId, string email, IPAddress? ip) => TryTake(
    [
        ($"s|{listId}|{SignInLimiter.Network(ip)}", PerTenMinutes, PerDay),
        ($"e|{listId}|{email.Trim().ToLowerInvariant()}", PerAddressPerDay, PerAddressPerDay),
    ]);

    private bool TryTake((string Key, int Short, int Day)[] limits)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            foreach (var (key, perShort, perDay) in limits)
            {
                var list = Recent(key, now);
                if (list.Count >= perDay || list.Count(t => now - t < Short) >= perShort) return false;
            }
            foreach (var (key, _, _) in limits) Recent(key, now).Add(now);
            return true;
        }
    }

    private List<DateTimeOffset> Recent(string key, DateTimeOffset now)
    {
        if (!_hits.TryGetValue(key, out var list)) _hits[key] = list = [];
        list.RemoveAll(t => now - t >= Day);
        if (_hits.Count > 100_000) foreach (var k in _hits.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList()) _hits.Remove(k);
        return list;
    }
}
