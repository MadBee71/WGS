using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace WGS.Services;

/// <summary>
/// Slows down password guessing against the web dashboard login. The dashboard listens on every
/// network interface over plain HTTP, and a user who forwards its port puts it straight on the
/// internet, so without this a password could be tried without limit.
///
/// Two counters, both over a sliding window: failed logins per client address and failed logins per
/// username. Either reaching its limit blocks further attempts for <see cref="BlockFor"/>; a
/// successful login clears both. The block is time-limited only, so nobody is locked out for good —
/// and the WGS app itself never goes through this (it manages users locally).
/// </summary>
public sealed class LoginGuard
{
    public const int MaxFailuresPerAddress  = 10;
    public const int MaxFailuresPerUsername = 10;
    public static readonly TimeSpan Window   = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan BlockFor = TimeSpan.FromMinutes(15);

    private sealed class Entry
    {
        public readonly Queue<DateTime> Failures = new();
        public DateTime BlockedUntil;
    }

    private readonly Dictionary<string, Entry> _byAddress  = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Entry> _byUsername = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>How long the caller still has to wait, or null when a login attempt is allowed.</summary>
    public TimeSpan? BlockedFor(string address, string username)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            var a = Remaining(_byAddress, address, now);
            var u = string.IsNullOrEmpty(username) ? null : Remaining(_byUsername, username, now);
            if (a == null) return u;
            if (u == null) return a;
            return a > u ? a : u;
        }
    }

    /// <summary>Records a failed attempt. Returns true when this failure started a block.</summary>
    public bool RecordFailure(string address, string username)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            bool blocked = Add(_byAddress, address, MaxFailuresPerAddress, now);
            if (!string.IsNullOrEmpty(username))
                blocked |= Add(_byUsername, username, MaxFailuresPerUsername, now);
            Prune(now);
            return blocked;
        }
    }

    public void RecordSuccess(string address, string username)
    {
        lock (_lock)
        {
            _byAddress.Remove(address);
            if (!string.IsNullOrEmpty(username)) _byUsername.Remove(username);
        }
    }

    private static TimeSpan? Remaining(Dictionary<string, Entry> map, string key, DateTime now) =>
        map.TryGetValue(key, out var e) && e.BlockedUntil > now ? e.BlockedUntil - now : null;

    private static bool Add(Dictionary<string, Entry> map, string key, int max, DateTime now)
    {
        if (!map.TryGetValue(key, out var e)) map[key] = e = new Entry();
        while (e.Failures.Count > 0 && now - e.Failures.Peek() > Window) e.Failures.Dequeue();
        e.Failures.Enqueue(now);
        if (e.Failures.Count < max || e.BlockedUntil > now) return false;
        e.BlockedUntil = now + BlockFor;
        e.Failures.Clear();
        return true;
    }

    // Keeps the maps from growing without bound when many different addresses / names are tried.
    private void Prune(DateTime now)
    {
        if (_byAddress.Count + _byUsername.Count < 2000) return;
        foreach (var map in new[] { _byAddress, _byUsername })
            foreach (var key in map.Where(kv => kv.Value.BlockedUntil <= now
                         && (kv.Value.Failures.Count == 0 || now - kv.Value.Failures.Last() > Window))
                     .Select(kv => kv.Key).ToList())
                map.Remove(key);
    }

    /// <summary>
    /// The address a request really comes from. A tunnel or reverse proxy on this same PC (for example
    /// cloudflared) connects from 127.0.0.1 and names the real client in a header; that header is only
    /// believed for such local connections, so a client connecting directly can't fake its address.
    /// </summary>
    public static string ClientAddress(HttpListenerRequest req)
    {
        var remote = req.RemoteEndPoint?.Address;
        if (remote != null && IPAddress.IsLoopback(remote))
        {
            var fwd = req.Headers["CF-Connecting-IP"];
            if (string.IsNullOrWhiteSpace(fwd)) fwd = req.Headers["X-Forwarded-For"]?.Split(',')[0];
            if (!string.IsNullOrWhiteSpace(fwd) && IPAddress.TryParse(fwd.Trim(), out var real)) return real.ToString();
        }
        return remote?.ToString() ?? "unknown";
    }
}

/// <summary>Time-based one-time passwords (RFC 6238: HMAC-SHA1, 30-second steps, 6 digits) — the codes
/// shown by Google Authenticator, Microsoft Authenticator, Authy, 2FAS and similar apps.</summary>
public static class Totp
{
    private const int StepSeconds = 30;
    private const string Base32Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => ToBase32(RandomNumberGenerator.GetBytes(20));

    public static string OtpAuthUri(string username, string secret) =>
        $"otpauth://totp/{Uri.EscapeDataString("WGS:" + username)}?secret={secret}&issuer=WGS&algorithm=SHA1&digits=6&period={StepSeconds}";

    /// <summary>Secret grouped in fours for typing into an app by hand.</summary>
    public static string Pretty(string secret) =>
        string.Join(" ", Enumerable.Range(0, (secret.Length + 3) / 4).Select(i => secret.Substring(i * 4, Math.Min(4, secret.Length - i * 4))));

    public static long CurrentStep() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>
    /// The time step the code belongs to (the current one or one either side, for clock drift), or null.
    /// The caller stores the step and refuses steps at or before it, so a code can't be used twice.
    /// </summary>
    public static long? Verify(string secret, string? code, long lastUsedStep = 0)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != 6) return null;
        byte[] key;
        try { key = FromBase32(secret); } catch { return null; }
        var now = CurrentStep();
        for (long step = now - 1; step <= now + 1; step++)
        {
            if (step <= lastUsedStep) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), Encoding.ASCII.GetBytes(code)))
                return step;
        }
        return null;
    }

    public static string Code(byte[] key, long step)
    {
        var msg = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(msg);
        var hash = HMACSHA1.HashData(key, msg);
        int offset = hash[^1] & 0x0F;
        int bin = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    public static string ToBase32(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Base32Chars[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Base32Chars[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string s)
    {
        s = s.Replace(" ", "").TrimEnd('=').ToUpperInvariant();
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s)
        {
            int v = Base32Chars.IndexOf(c);
            if (v < 0) throw new FormatException("Not base32");
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF)); bits -= 8; }
        }
        return bytes.ToArray();
    }
}
