using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MarketPilot.Core.Services.Universalis;
using Xunit;

namespace MarketPilot.Core.Tests;

public class UniversalisTests
{
    private const string Body = """
        {"itemID":42,"lastUploadTime":1234567890000,
         "listings":[{"pricePerUnit":101,"quantity":2,"hq":false,"retainerID":"abc","worldID":63}],
         "recentHistory":[{"pricePerUnit":100,"quantity":2,"hq":false,"timestamp":1234567890}]}
        """;
    private static HttpResponseMessage Ok(string body = Body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Uris { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Uris.Add(request.RequestUri!.ToString());
            Assert.StartsWith("AutoTataru", request.Headers.UserAgent.ToString());
            return send(request, token);
        }
    }

    private sealed class Clock
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public List<TimeSpan> Waits { get; } = [];
        public Task Delay(TimeSpan duration, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Waits.Add(duration); Now += duration;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DeserializesSchema_AndCachesByWorldQualityAndSampleSize()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Ok()));
        using var http = new HttpClient(handler);
        var clock = new Clock(); var client = new UniversalisClient(http, () => clock.Now, clock.Delay);
        var first = await client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1234567890000, first.Data.LastUploadTime);
        Assert.Equal(1234567890, Assert.Single(first.Data.RecentHistory!).Timestamp);
        Assert.Equal("abc", Assert.Single(first.Data.Listings!).RetainerID);
        Assert.Same(first, await client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
        await client.GetAsync(42, true, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        await client.GetAsync(42, false, 3, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        await client.GetAsync(42, false, 20, "Aether", TestContext.Current.CancellationToken);
        Assert.Equal(4, handler.Calls);
        Assert.Equal("https://universalis.app/api/v2/Gilgamesh/42?hq=false&entries=20", handler.Uris[0]);
        Assert.All(clock.Waits, t => Assert.Equal(TimeSpan.FromSeconds(1), t));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.NotSame(first, await client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(5, handler.Calls);
    }

    [Fact]
    public async Task AnyWorldOrDataCentreIsAScope_AndTheSnapshotSaysWhichItWas()
    {
        // M15: nothing is limited to Gilgamesh or Aether any more; made-up names prove no list of known ones is kept.
        using var handler = new FakeHandler((_, _) => Task.FromResult(Ok()));
        using var http = new HttpClient(handler);
        var clock = new Clock(); var client = new UniversalisClient(http, () => clock.Now, clock.Delay);
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("Homeworld", (await client.GetAsync(42, false, 20, "Homeworld", token)).World);
        Assert.Equal("North-Centre", (await client.GetAsync(42, false, 20, "North-Centre", token)).World);
        Assert.Equal("https://universalis.app/api/v2/North-Centre/42?hq=false&entries=20", handler.Uris[1]);

        foreach (var bad in new[] { "", "  ", "Bad\nScope", new string('x', 65) })
            await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync(42, false, 20, bad, token));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(408)]
    public async Task TransientFailures_RetryWithBackoff_ThenCacheSuccess(int status)
    {
        var count = 0;
        using var handler = new FakeHandler((_, _) => Task.FromResult(++count < 3 ? new((HttpStatusCode)status) : Ok()));
        using var http = new HttpClient(handler);
        var clock = new Clock(); var client = new UniversalisClient(http, () => clock.Now, clock.Delay);
        await client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, clock.Waits);
        await client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfter_HonorsDeltaOrDate(bool date)
    {
        var count = 0; var clock = new Clock();
        using var handler = new FakeHandler((_, _) =>
        {
            var response = ++count == 1 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Ok();
            response.Headers.RetryAfter = date ? new RetryConditionHeaderValue(clock.Now.AddSeconds(10)) :
                new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        await new UniversalisClient(http, () => clock.Now, clock.Delay).GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(clock.Waits));
    }

    [Theory]
    [InlineData(404, 1)]
    [InlineData(400, 1)]
    [InlineData(500, 3)]
    public async Task Failure_IsBoundedAndNeverCached(int status, int expectedCalls)
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        using var http = new HttpClient(handler);
        var clock = new Clock(); var client = new UniversalisClient(http, () => clock.Now, clock.Delay);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(expectedCalls, handler.Calls);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(expectedCalls * 2, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetworkErrorsAndTimeouts_Retry(bool timeout)
    {
        var count = 0;
        using var handler = new FakeHandler((_, _) => ++count < 3
            ? Task.FromException<HttpResponseMessage>(timeout ? new TaskCanceledException() : new HttpRequestException("offline"))
            : Task.FromResult(Ok()));
        using var http = new HttpClient(handler); var clock = new Clock();
        await new UniversalisClient(http, () => clock.Now, clock.Delay).GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"itemID\":43,\"lastUploadTime\":1}")]
    [InlineData("{\"itemID\":42,\"lastUploadTime\":1,\"listings\":[null]}")]
    [InlineData("{\"itemID\":42,\"lastUploadTime\":1,\"listings\":[{\"pricePerUnit\":1,\"quantity\":1}]}")]
    public async Task MalformedPayload_IsNotRetriedOrCached(string body)
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Ok(body)));
        using var http = new HttpClient(handler); var clock = new Clock();
        var client = new UniversalisClient(http, () => clock.Now, clock.Delay);
        await Assert.ThrowsAsync<JsonException>(() => client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
        await Assert.ThrowsAsync<JsonException>(() => client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task NullArrays_AreValidEmptyMarket()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Ok("{\"itemID\":42,\"lastUploadTime\":0,\"listings\":null,\"recentHistory\":null}")));
        using var http = new HttpClient(handler);
        var result = await new UniversalisClient(http).GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(result.Data.Listings);
    }

    [Fact]
    public async Task ConcurrentSameQuery_CoalescesThroughCache_AndQueuedCallerCanCancel()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>();
        using var handler = new FakeHandler((_, _) => response.Task);
        using var http = new HttpClient(handler);
        var client = new UniversalisClient(http);
        var first = client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var cancelled = client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: cancellation.Token);
        var second = client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        response.SetResult(Ok());
        Assert.Same(await first, await second);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CancellationDuringHttp_DoesNotRetry_AndReleasesGate()
    {
        var count = 0;
        using var handler = new FakeHandler(async (_, token) =>
        {
            if (++count == 1) await Task.Delay(Timeout.Infinite, token);
            return Ok();
        });
        using var http = new HttpClient(handler); var clock = new Clock();
        var client = new UniversalisClient(http, () => clock.Now, clock.Delay);
        using var cancellation = new CancellationTokenSource();
        var task = client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, handler.Calls);
        await client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CancellationDuringBackoff_StopsRetries()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        using var http = new HttpClient(handler);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var client = new UniversalisClient(http, delay: (_, token) =>
        {
            cancellation.Cancel();
            return Task.FromCanceled(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetAsync(42, false, 20, "Gilgamesh", cancellationToken: cancellation.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Cache_IsBoundedTo128Queries()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Ok()));
        using var http = new HttpClient(handler);
        var clock = new Clock();
        // Keep virtual time fixed so expiration cannot hide an unbounded cache.
        var client = new UniversalisClient(http, () => clock.Now, (_, _) => Task.CompletedTask);
        for (var count = 3; count <= 131; count++)
            await client.GetAsync(42, false, count, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(129, handler.Calls);
        await client.GetAsync(42, false, 131, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(129, handler.Calls);
        await client.GetAsync(42, false, 3, "Gilgamesh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(130, handler.Calls);
    }
}
