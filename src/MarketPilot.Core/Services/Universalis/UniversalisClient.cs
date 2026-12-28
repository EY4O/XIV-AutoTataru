using System.Net;
using System.Net.Http.Json;

namespace MarketPilot.Core.Services.Universalis;

/// <summary>Caller owns HttpClient. One request at a time, at most one per second, including retries.</summary>
/// <param name="userAgent">Names the plugin and its release to Universalis, e.g. "AutoTataru/0.9.0.0" (A-004).</param>
public sealed class UniversalisClient(
    HttpClient http,
    Func<DateTimeOffset>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    string userAgent = "AutoTataru")
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, MarketSnapshot> cache = [];
    private DateTimeOffset nextRequest;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);

    /// <summary>The longest a caller waits for its turn after a "Retry-After"; a longer pause fails at once.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    /// <summary>The longest pause a "Retry-After" can ask for.</summary>
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(15);

    private static string Pause(TimeSpan time) =>
        time < TimeSpan.FromMinutes(2) ? $"{time.TotalSeconds:0} seconds" : $"{time.TotalMinutes:0} minutes";

    /// <param name="scope">
    /// A world or data-centre name as Universalis spells them: the home world for selling, the data centre the player is
    /// on for buying (M15). The snapshot carries it, so callers can check what they were given.
    /// </param>
    public async Task<MarketSnapshot> GetAsync(uint itemId, bool hq, int historyCount, string scope,
        CancellationToken cancellationToken = default)
    {
        if (itemId == 0) throw new ArgumentOutOfRangeException(nameof(itemId));
        if (historyCount is < 3 or > 200) throw new ArgumentOutOfRangeException(nameof(historyCount));
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 64 || scope.Any(char.IsControl))
            throw new ArgumentException("Give a world or data-centre name.", nameof(scope));
        var key = $"{Uri.EscapeDataString(scope)}/{itemId}?hq={hq.ToString().ToLowerInvariant()}&entries={historyCount}";
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cache.TryGetValue(key, out var cached) && now() - cached.FetchedAt < CacheLifetime)
                return cached;

            for (var attempt = 0; ; attempt++)
            {
                var pause = nextRequest - now();
                // Universalis asked for a long pause: say so at once instead of holding every caller in the queue (D-130).
                if (pause > MaxWait) throw new HttpRequestException($"Universalis asked for a pause; try again in {Pause(pause)}.");
                if (pause > TimeSpan.Zero) await wait(pause, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                nextRequest = now().AddSeconds(1);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, "https://universalis.app/api/v2/" + key);
                    request.Headers.UserAgent.ParseAdd(userAgent);
                    using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                        (int)response.StatusCode >= 500)
                    {
                        var retryAfter = response.Headers.RetryAfter;
                        var backoff = retryAfter?.Delta ?? (retryAfter?.Date - now()) ?? TimeSpan.FromSeconds(1 << attempt);
                        if (backoff < TimeSpan.FromSeconds(1)) backoff = TimeSpan.FromSeconds(1);
                        if (backoff > MaxPause) backoff = MaxPause; // a broken header must not close the plugin's pricing for days
                        nextRequest = now() + backoff;
                        if (attempt < 2) continue;
                    }
                    response.EnsureSuccessStatusCode();
                    var data = await response.Content.ReadFromJsonAsync<MarketData>(cancellationToken).ConfigureAwait(false);
                    if (data == null || data.ItemID != itemId || data.LastUploadTime < 0 ||
                        data.Listings?.Any(l => l is null) == true || data.RecentHistory?.Any(s => s is null) == true)
                        throw new System.Text.Json.JsonException("Invalid Universalis market response.");
                    var snapshot = new MarketSnapshot(scope, now(), data);
                    // Eviction scans at most 128 entries; switch to LRU only if the cache grows substantially.
                    cache.Remove(key);
                    if (cache.Count >= 128) cache.Remove(cache.MinBy(entry => entry.Value.FetchedAt).Key);
                    cache[key] = snapshot;
                    return snapshot;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == null && attempt < 2)
                {
                    nextRequest = now().AddSeconds(1 << attempt);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < 2)
                {
                    nextRequest = now().AddSeconds(1 << attempt);
                }
            }
        }
        finally { gate.Release(); }
    }
}
