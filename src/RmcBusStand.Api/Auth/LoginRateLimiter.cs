using System.Collections.Concurrent;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Auth;

/// <summary>In-memory (single instance) limiter: 5 failed logins per minute per username + IP.</summary>
public sealed class LoginRateLimiter
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly IClock _clock;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _failures = new();

    public LoginRateLimiter(IClock clock) => _clock = clock;

    public bool IsBlocked(string username, string ip)
    {
        var queue = _failures.GetOrAdd(Key(username, ip), _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            Prune(queue);
            return queue.Count >= MaxFailures;
        }
    }

    public void RecordFailure(string username, string ip)
    {
        var queue = _failures.GetOrAdd(Key(username, ip), _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            Prune(queue);
            queue.Enqueue(_clock.UtcNow);
        }
    }

    private void Prune(Queue<DateTimeOffset> queue)
    {
        var cutoff = _clock.UtcNow - Window;
        while (queue.Count > 0 && queue.Peek() <= cutoff)
            queue.Dequeue();
    }

    private static string Key(string username, string ip) => $"{username.Trim().ToLowerInvariant()}|{ip}";
}
