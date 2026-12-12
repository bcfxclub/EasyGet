using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public sealed class SharedRequestsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task Clear_ImmediatelyCancelsWaitersAndDiscardsLateSuccessFromAnUncooperativeProvider()
    {
        var requests = new SharedRequests<string>(StringComparer.OrdinalIgnoreCase, _ => true);
        var producer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        var first = requests.RunAsync("platform", token =>
        {
            oldToken = token;
            return producer.Task;
        }, CancellationToken.None);
        var second = requests.RunAsync("PLATFORM", _ => throw new InvalidOperationException(), CancellationToken.None);

        requests.Clear("Platform");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Timeout));
        Assert.True(oldToken.IsCancellationRequested);
        Assert.False(producer.Task.IsCompleted);
        Assert.Equal("fresh", await requests.RunAsync("platform", _ => Task.FromResult("fresh"), default));
        producer.SetResult("stale");
        await WaitForDisposalAsync(oldToken);

        Assert.Equal("fresh", await requests.RunAsync("platform", _ => throw new InvalidOperationException(), default));
        requests.Clear("platform");
        Assert.Equal(0, requests.CachedCount);
    }

    [Fact]
    public async Task Clear_KeepsCancellationSourceAliveUntilCallbacksFinish()
    {
        var requests = new SharedRequests<int>(StringComparer.Ordinal);
        var producer = new TaskCompletionSource<int>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        CancellationToken workToken = default;
        var waiter = requests.RunAsync("key", token =>
        {
            workToken = token;
            token.Register(() =>
            {
                entered.TrySetResult();
                release.Wait(Timeout);
            });
            return producer.Task;
        }, default);

        try
        {
            requests.Clear("key");
            await entered.Task.WaitAsync(Timeout);
            producer.SetResult(17);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(Timeout));
            Assert.True(workToken.WaitHandle.WaitOne(0));
        }
        finally
        {
            release.Set();
        }
        await WaitForDisposalAsync(workToken);
    }

    [Fact]
    public async Task OneCancelledWaiterDoesNotCancelTheProviderOrOtherConsumers()
    {
        var requests = new SharedRequests<int>(StringComparer.Ordinal);
        var producer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        CancellationToken workToken = default;
        var first = requests.RunAsync("key", token =>
        {
            workToken = token;
            return producer.Task;
        }, cancellation.Token);
        var other = requests.RunAsync("key", _ => throw new InvalidOperationException(), default);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        Assert.False(workToken.IsCancellationRequested);
        producer.SetResult(7);
        Assert.Equal(7, await other.WaitAsync(Timeout));
        await WaitForDisposalAsync(workToken);
        Assert.Equal(8, await requests.RunAsync("key", _ => Task.FromResult(8), default));
    }

    [Fact]
    public async Task RetentionIsBoundedAndExpiredColdKeysAreSweptWithConstantWork()
    {
        var checks = 0;
        var cutoff = -1;
        var requests = new SharedRequests<int>(StringComparer.Ordinal, result =>
        {
            checks++;
            return result > cutoff;
        });
        for (var i = 0; i < 1000; i++)
            await requests.RunAsync(i.ToString(), _ => Task.FromResult(i), default);
        Assert.Equal(SharedRequests<int>.CacheLimit, requests.CachedCount);

        cutoff = 1000;
        for (var i = 0; i < SharedRequests<int>.CacheLimit; i++)
        {
            checks = 0;
            await requests.RunAsync("other", _ => Task.FromResult(0), default);
            Assert.InRange(checks, 1, 5);
        }
        Assert.Equal(0, requests.CachedCount);
    }

    [Fact]
    public async Task AFailedOrExpiredResultIsNeverReusedAndTheProducerTokenIsReleased()
    {
        var current = 1;
        var requests = new SharedRequests<int>(StringComparer.Ordinal, value => value == current);
        CancellationToken failedToken = default;
        await Assert.ThrowsAsync<IOException>(() => requests.RunAsync("key", token =>
        {
            failedToken = token;
            throw new IOException("transient failure");
        }, default));
        await WaitForDisposalAsync(failedToken);

        CancellationToken cachedToken = default;
        Assert.Equal(1, await requests.RunAsync("key", token =>
        {
            cachedToken = token;
            return Task.FromResult(1);
        }, default));
        await WaitForDisposalAsync(cachedToken);
        Assert.Equal(1, await requests.RunAsync("key", _ => throw new InvalidOperationException(), default));
        current++;
        Assert.Equal(2, await requests.RunAsync("key", _ => Task.FromResult(2), default));
    }

    private static async Task WaitForDisposalAsync(CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            try { _ = token.WaitHandle; }
            catch (ObjectDisposedException) { return; }
            await Task.Delay(10, timeout.Token);
        }
    }
}
