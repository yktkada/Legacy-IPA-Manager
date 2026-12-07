using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace IdeviceWeb.Security;

internal sealed record PinVerificationResult(bool Ok, bool LockedOut, int RetryAfterSeconds);

internal sealed class LanSecurityService
{
    public const string SessionCookieName = "ideviceweb_sid";
    internal const int MaxFailureEntries = 1024;
    private const int MaxFailuresBeforeLockout = 5;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan OtaTicketLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LoginCsrfLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureStaleWindow = TimeSpan.FromMinutes(15);

    private byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, FailureState> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _pinLock = new();
    private readonly Lock _failurePruneLock = new();
    private string _currentPin = GenerateRandomPin();

    public string CurrentPin
    {
        get
        {
            lock (_pinLock)
            {
                return _currentPin;
            }
        }
    }

    public string RefreshPin()
    {
        lock (_pinLock)
        {
            _currentPin = GenerateRandomPin();
            Volatile.Write(ref _hmacKey, RandomNumberGenerator.GetBytes(32));
            _failures.Clear();
            return _currentPin;
        }
    }

    public PinVerificationResult VerifyPin(string? candidate, string clientIp, DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var key = string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();

        if (_failures.TryGetValue(key, out var existing) && existing.LockedUntil > currentTime)
        {
            var remaining = (int)Math.Ceiling((existing.LockedUntil - currentTime).TotalSeconds);
            return new PinVerificationResult(false, true, Math.Max(1, remaining));
        }

        var expectedBytes = Encoding.UTF8.GetBytes(CurrentPin);
        var actualBytes = Encoding.UTF8.GetBytes((candidate ?? string.Empty).Trim());

        var match = expectedBytes.Length == actualBytes.Length
                    && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);

        if (match)
        {
            _failures.TryRemove(key, out _);
            return new PinVerificationResult(true, false, 0);
        }

        if (_failures.Count >= MaxFailureEntries && !_failures.ContainsKey(key))
            PruneFailureEntries(currentTime);

        var updated = _failures.AddOrUpdate(
            key,
            _ => new FailureState(1, DateTimeOffset.MinValue, currentTime),
            (_, prev) =>
            {
                var count = prev.LockedUntil > currentTime ? prev.Count : prev.Count + 1;
                if (count < MaxFailuresBeforeLockout)
                    return new FailureState(count, DateTimeOffset.MinValue, currentTime);

                var exponent = Math.Min(count - MaxFailuresBeforeLockout, 5);
                var lockSeconds = 30 * (1 << exponent);
                return new FailureState(count, currentTime.AddSeconds(lockSeconds), currentTime);
            });

        if (updated.LockedUntil > currentTime)
        {
            var remaining = (int)Math.Ceiling((updated.LockedUntil - currentTime).TotalSeconds);
            return new PinVerificationResult(false, true, Math.Max(1, remaining));
        }

        return new PinVerificationResult(false, false, 0);
    }

    public string CreateSessionToken(DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var expires = currentTime.Add(SessionLifetime).ToUnixTimeSeconds();
        var payload = $"{sessionId}.{expires}";
        var sig = ComputeHmacHex($"session:{payload}");
        return $"{payload}.{sig}";
    }

    public bool TryValidateSessionToken(string? token, out string sessionId, DateTimeOffset? now = null)
    {
        sessionId = string.Empty;
        if (string.IsNullOrWhiteSpace(token)) return false;

        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        if (!long.TryParse(parts[1], out var expires)) return false;

        var currentTime = now ?? DateTimeOffset.UtcNow;
        if (expires < currentTime.ToUnixTimeSeconds()) return false;

        var payload = $"{parts[0]}.{parts[1]}";
        var expectedSig = ComputeHmacHex($"session:{payload}");
        if (!FixedTimeEqualsHex(expectedSig, parts[2])) return false;

        sessionId = parts[0];
        return sessionId.Length > 0;
    }

    public string CreateCsrfToken(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return ComputeHmacHex($"csrf:{sessionId}");
    }

    public bool ValidateCsrfToken(string sessionId, string? csrfToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(csrfToken))
            return false;

        var expected = CreateCsrfToken(sessionId);
        return FixedTimeEqualsHex(expected, csrfToken.Trim());
    }

    public string CreateLoginCsrfToken(DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var expires = currentTime.Add(LoginCsrfLifetime).ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var payload = $"{expires}.{nonce}";
        var sig = ComputeHmacHex($"login-csrf:{payload}");
        return $"{payload}.{sig}";
    }

    public bool ValidateLoginCsrfToken(string? token, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var parts = token.Trim().Split('.');
        if (parts.Length != 3 || !long.TryParse(parts[0], out var expires))
            return false;

        var currentTime = now ?? DateTimeOffset.UtcNow;
        if (expires < currentTime.ToUnixTimeSeconds())
            return false;

        var payload = $"{parts[0]}.{parts[1]}";
        var expected = ComputeHmacHex($"login-csrf:{payload}");
        return FixedTimeEqualsHex(expected, parts[2]);
    }

    public string CreateOtaTicket(long packageId, string clientIp, DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var expires = currentTime.Add(OtaTicketLifetime).ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var normalizedIp = NormalizeIpKey(clientIp);
        var payload = $"{packageId}.{expires}.{nonce}";
        var sig = ComputeHmacHex($"ota:{payload}:{normalizedIp}");
        return $"{payload}.{sig}";
    }

    public static bool TryParseOtaTicketPackageId(string? ticket, out long packageId)
    {
        packageId = 0;
        if (string.IsNullOrWhiteSpace(ticket)) return false;
        var dot = ticket.IndexOf('.');
        return dot > 0 && long.TryParse(ticket[..dot], out packageId) && packageId > 0;
    }

    public bool TryValidateOtaTicket(string? ticket, long packageId, string clientIp, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(ticket)) return false;

        var parts = ticket.Split('.');
        if (parts.Length != 4) return false;
        if (!long.TryParse(parts[0], out var ticketPackageId) || ticketPackageId != packageId) return false;
        if (!long.TryParse(parts[1], out var expires)) return false;

        var currentTime = now ?? DateTimeOffset.UtcNow;
        if (expires < currentTime.ToUnixTimeSeconds()) return false;

        var normalizedIp = NormalizeIpKey(clientIp);
        var payload = $"{parts[0]}.{parts[1]}.{parts[2]}";
        var expectedSig = ComputeHmacHex($"ota:{payload}:{normalizedIp}");
        return FixedTimeEqualsHex(expectedSig, parts[3]);
    }

    public static bool IsAllowedHostHeader(string? hostHeader, IReadOnlyCollection<string> allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;

        var hostOnly = StripPort(hostHeader.Trim());
        if (string.IsNullOrWhiteSpace(hostOnly))
            return false;

        if (string.Equals(hostOnly, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostOnly, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(hostOnly, "::1", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var allowed in allowedHosts)
        {
            if (string.Equals(hostOnly, allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string StripPort(string host)
    {
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            return close > 1 ? host[1..close] : string.Empty;
        }

        var colon = host.LastIndexOf(':');
        return colon > 0 ? host[..colon] : host;
    }

    private static string GenerateRandomPin()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string NormalizeIpKey(string? clientIp)
        => string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();

    private string ComputeHmacHex(string data)
    {
        var key = Volatile.Read(ref _hmacKey);
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(mac);
    }

    private static bool FixedTimeEqualsHex(string expectedHex, string actualHex)
    {
        var a = Encoding.UTF8.GetBytes(expectedHex);
        var b = Encoding.UTF8.GetBytes(actualHex);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private void PruneFailureEntries(DateTimeOffset now)
    {
        lock (_failurePruneLock)
        {
            if (_failures.Count < MaxFailureEntries)
                return;

            foreach (var kv in _failures)
            {
                var lockedExpired = kv.Value.LockedUntil != DateTimeOffset.MinValue && kv.Value.LockedUntil <= now;
                var unlockedStale = kv.Value.LockedUntil == DateTimeOffset.MinValue && (now - kv.Value.LastSeen) >= FailureStaleWindow;
                if (lockedExpired || unlockedStale)
                    _failures.TryRemove(kv.Key, out _);
            }

            if (_failures.Count < MaxFailureEntries)
                return;

            var targetKeep = (MaxFailureEntries * 3) / 4;
            var toRemove = _failures
                .OrderBy(kv => kv.Value.LastSeen)
                .Take(Math.Max(1, _failures.Count - targetKeep))
                .Select(kv => kv.Key)
                .ToArray();

            foreach (var k in toRemove)
                _failures.TryRemove(k, out _);
        }
    }

    private sealed record FailureState(int Count, DateTimeOffset LockedUntil, DateTimeOffset LastSeen);
}
