using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Auth;

/// <summary>
/// In-memory (single instance) limiter: 5 failed logins per minute per username + IP.
/// An attempt reserves its slot before the password is verified, so parallel attempts
/// cannot all slip under the limit; a successful login releases its slot.
/// </summary>
public sealed class LoginRateLimiter
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly IClock _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _attempts = new();

    public LoginRateLimiter(IClock clock) => _clock = clock;

    /// <summary>Reserves a slot; null when the limit is already reached.</summary>
    public Reservation? TryReserve(string username, string ip)
    {
        var key = Key(username, ip);
        lock (_gate)
        {
            var now = _clock.UtcNow;
            PruneAll(now);
            if (!_attempts.TryGetValue(key, out var list))
                _attempts[key] = list = new List<DateTimeOffset>();
            if (list.Count >= MaxFailures)
                return null;
            list.Add(now);
            return new Reservation(key, now);
        }
    }

    /// <summary>Gives the slot back (successful login does not count).</summary>
    public void Release(Reservation reservation)
    {
        lock (_gate)
        {
            if (!_attempts.TryGetValue(reservation.Key, out var list))
                return;
            list.Remove(reservation.At);
            if (list.Count == 0)
                _attempts.Remove(reservation.Key);
        }
    }

    private void PruneAll(DateTimeOffset now)
    {
        var cutoff = now - Window;
        foreach (var key in _attempts.Keys.ToList())
        {
            var list = _attempts[key];
            list.RemoveAll(t => t <= cutoff);
            if (list.Count == 0)
                _attempts.Remove(key);
        }
    }

    private static string Key(string username, string ip) => $"{username.Trim().ToLowerInvariant()}|{ip}";

    public sealed record Reservation(string Key, DateTimeOffset At);
}
