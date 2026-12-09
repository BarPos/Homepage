using System.Net;
using System.Net.Sockets;

namespace Homepage.Web.Rendering;

/// <summary>
/// Limits failed sign-ins without locking accounts (a lockout lets anyone keep an admin out with five wrong guesses).
/// Within 15 minutes: 5 failures per account from one network, 20 per network, 50 per account from all networks.
/// A slot is reserved before the password is checked, so parallel guesses cannot get more tries than the limit.
/// IPv6 clients count per /64, the smallest block a user normally controls.
/// <para>
/// A network that reaches one of its limits is blocked: every sign-in from it is refused without checking the password,
/// first for 15 minutes, and longer each time it comes back for more (1 hour, 6 hours, 1 day, 1 week). A network that
/// stays quiet for a day after its block ends starts again at 15 minutes. Blocks are kept in memory: a restart clears them.
/// </para>
/// </summary>
public sealed class SignInLimiter(TimeProvider time)
{
    public const int PerAccountAndNetwork = 5, PerNetwork = 20, PerAccount = 50;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>How long the 1st, 2nd, … block of a network lasts.</summary>
    public static readonly TimeSpan[] BlockSteps =
        [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromDays(1), TimeSpan.FromDays(7)];

    /// <summary>Quiet time after a block ends before the next block starts again at the first step.</summary>
    public static readonly TimeSpan Forgive = TimeSpan.FromDays(1);

    /// <summary>
    /// Why an attempt was refused. <paramref name="Level"/> is the block's step (1 = 15 minutes); 0 means the account is
    /// being guessed from many networks and only it is limited, not the network. <paramref name="Started"/>: this attempt
    /// started the block. <paramref name="Refused"/>: attempts refused in this block so far, this one included.
    /// </summary>
    public sealed record Refusal(string Network, int Level, DateTimeOffset Until, bool Started, int Refused);

    private sealed class Block
    {
        public int Level;
        public DateTimeOffset Until;
        public int Refused;
    }

    private readonly Dictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Block> _blocks = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public static string Network(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip.ToString();
        var b = ip.GetAddressBytes();
        Array.Clear(b, 8, 8);
        return new IPAddress(b) + "/64";
    }

    /// <summary>Reserves one attempt; null when a limit is reached. Call <see cref="Succeeded"/> to give it back.</summary>
    public string[]? TryReserve(string account, IPAddress? ip) => TryReserve(account, ip, out _);

    /// <summary>Reserves one attempt, or says why not (<paramref name="refusal"/>).</summary>
    public string[]? TryReserve(string account, IPAddress? ip, out Refusal? refusal)
    {
        var net = Network(ip);
        var keys = new[] { $"a|{account}|{net}", $"n|{net}", $"a|{account}" };
        var limits = new[] { PerAccountAndNetwork, PerNetwork, PerAccount };
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_blocks.TryGetValue(net, out var block) && block.Until > now)
            {
                block.Refused++;
                refusal = new Refusal(net, block.Level, block.Until, false, block.Refused);
                return null;
            }
            for (var i = 0; i < keys.Length; i++)
            {
                var recent = Recent(keys[i], now);
                if (recent.Count < limits[i]) continue;
                if (i == 2)
                {
                    // One account guessed from many networks: refuse for it alone; blocking networks would not help.
                    refusal = new Refusal(net, 0, recent.Min() + Window, false, 1);
                    return null;
                }
                var level = block is not null && now - block.Until < Forgive ? Math.Min(block.Level + 1, BlockSteps.Length) : 1;
                block = new Block { Level = level, Until = now + BlockSteps[level - 1], Refused = 1 };
                _blocks[net] = block;
                // The block replaces the counting: once it ends, the network starts from zero (and a new block is longer).
                foreach (var k in _failures.Keys.Where(k => k.EndsWith("|" + net, StringComparison.Ordinal) || k == $"n|{net}").ToList()) _failures.Remove(k);
                refusal = new Refusal(net, level, block.Until, true, 1);
                return null;
            }
            foreach (var k in keys) Recent(k, now).Add(now);
            refusal = null;
            return keys;
        }
    }

    /// <summary>A correct password: the reserved attempt does not count.</summary>
    public void Succeeded(string[] reservation)
    {
        lock (_lock)
            foreach (var k in reservation)
                if (_failures.TryGetValue(k, out var list) && list.Count > 0) list.RemoveAt(list.Count - 1);
    }

    /// <summary>Failures in the last 15 minutes: for this account from this network, and from this network in all.</summary>
    public (int AccountFromNetwork, int Network) Failures(string account, IPAddress? ip)
    {
        var net = Network(ip);
        var now = time.GetUtcNow();
        lock (_lock) return (Recent($"a|{account}|{net}", now).Count, Recent($"n|{net}", now).Count);
    }

    /// <summary>The networks blocked right now, longest block first.</summary>
    public IReadOnlyList<(string Network, int Level, DateTimeOffset Until, int Refused)> Blocked()
    {
        var now = time.GetUtcNow();
        lock (_lock)
            return _blocks.Where(kv => kv.Value.Until > now).OrderByDescending(kv => kv.Value.Until)
                .Select(kv => (kv.Key, kv.Value.Level, kv.Value.Until, kv.Value.Refused)).ToList();
    }

    /// <summary>Ends a network's block and forgets its history (an administrator's decision).</summary>
    public bool Unblock(string network)
    {
        lock (_lock) return _blocks.Remove(network);
    }

    private List<DateTimeOffset> Recent(string key, DateTimeOffset now)
    {
        if (!_failures.TryGetValue(key, out var list)) _failures[key] = list = [];
        list.RemoveAll(t => now - t > Window);
        if (_failures.Count > 100_000) foreach (var k in _failures.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList()) _failures.Remove(k);
        if (_blocks.Count > 10_000) foreach (var k in _blocks.Where(kv => now - kv.Value.Until > Forgive).Select(kv => kv.Key).ToList()) _blocks.Remove(k);
        return list;
    }
}
