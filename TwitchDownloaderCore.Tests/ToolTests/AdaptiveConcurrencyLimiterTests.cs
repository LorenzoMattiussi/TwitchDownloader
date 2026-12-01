using System.Diagnostics;
using TwitchDownloaderCore.Tools;

namespace TwitchDownloaderCore.Tests.ToolTests
{
    public class AdaptiveConcurrencyLimiterTests
    {
        [Fact]
        public async Task NeverExceedsTheLimit()
        {
            var limiter = new AdaptiveConcurrencyLimiter(maxLimit: 2, minLimit: 1, initialLimit: 2, rampUpSuccesses: 1000);

            var first = await limiter.AcquireAsync(CancellationToken.None);
            var second = await limiter.AcquireAsync(CancellationToken.None);

            Assert.Equal(2, limiter.InFlight);

            var third = limiter.AcquireAsync(CancellationToken.None).AsTask();
            var completed = await Task.WhenAny(third, Task.Delay(250, TestContext.Current.CancellationToken));
            Assert.NotSame(third, completed);
            Assert.Equal(1, limiter.Waiting);

            first.Dispose();

            var thirdLease = await third.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(2, limiter.InFlight);

            second.Dispose();
            thirdLease.Dispose();
            Assert.Equal(0, limiter.InFlight);
        }

        [Fact]
        public void ReportSuccessSlowlyRaisesTheLimit()
        {
            var limiter = new AdaptiveConcurrencyLimiter(maxLimit: 3, minLimit: 1, initialLimit: 1, rampUpSuccesses: 2);

            Assert.Equal(1, limiter.Limit);

            limiter.ReportSuccess();
            limiter.ReportSuccess();
            Assert.Equal(2, limiter.Limit);

            limiter.ReportSuccess();
            limiter.ReportSuccess();
            Assert.Equal(3, limiter.Limit);

            limiter.ReportSuccess();
            limiter.ReportSuccess();
            Assert.Equal(3, limiter.Limit); // Capped at the maximum
        }

        [Fact]
        public void ReportThrottledHalvesTheLimitDownToTheMinimum()
        {
            var limiter = new AdaptiveConcurrencyLimiter(maxLimit: 8, minLimit: 1, initialLimit: 8);

            limiter.ReportThrottled(TimeSpan.FromMilliseconds(1));
            Assert.Equal(4, limiter.Limit);

            limiter.ReportThrottled(TimeSpan.FromMilliseconds(1));
            Assert.Equal(2, limiter.Limit);

            limiter.ReportThrottled(TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, limiter.Limit);

            limiter.ReportThrottled(TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, limiter.Limit); // Never below the minimum
        }

        [Fact]
        public async Task ReportThrottledPausesNewAcquisitions()
        {
            var limiter = new AdaptiveConcurrencyLimiter(maxLimit: 2, minLimit: 1, initialLimit: 2);

            limiter.ReportThrottled(TimeSpan.FromSeconds(1));

            var stopwatch = Stopwatch.StartNew();
            using var lease = await limiter.AcquireAsync(CancellationToken.None);
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(800), $"Acquired a slot after only {stopwatch.Elapsed.TotalMilliseconds:F0}ms while throttled.");
        }

        [Fact]
        public async Task CanceledWaiterDoesNotLeakASlot()
        {
            var limiter = new AdaptiveConcurrencyLimiter(maxLimit: 1, minLimit: 1, initialLimit: 1);

            var held = await limiter.AcquireAsync(CancellationToken.None);

            using var cts = new CancellationTokenSource();
            var pending = limiter.AcquireAsync(cts.Token).AsTask();
            Assert.Equal(1, limiter.Waiting);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, limiter.Waiting);

            held.Dispose();

            using var after = await limiter.AcquireAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(1, limiter.InFlight);
        }

        [Fact]
        public async Task RateLimitAllowsInitialBurstThenPacesRequests()
        {
            var limiter = new AdaptiveConcurrencyLimiter(
                maxLimit: 4,
                minLimit: 1,
                initialLimit: 4,
                rampUpSuccesses: 1000,
                maxRequestsPerSecond: 10,
                maxBurst: 2);

            var stopwatch = Stopwatch.StartNew();

            // First 2 acquisitions use the burst immediately
            for (var i = 0; i < 2; i++)
            {
                using var lease = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
            }

            Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(90), $"Initial burst took {stopwatch.Elapsed.TotalMilliseconds:F0}ms.");

            // Next 2 acquisitions must be paced at ~100ms intervals (>= ~150ms for 2 intervals, allowing timer jitter)
            for (var i = 0; i < 2; i++)
            {
                using var lease = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
            }

            Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(150), $"Paced acquisitions completed too fast in {stopwatch.Elapsed.TotalMilliseconds:F0}ms.");
        }

        [Fact]
        public async Task RateLimitedConcurrentWaitersAllCompleteWithoutDeadlock()
        {
            var limiter = new AdaptiveConcurrencyLimiter(
                maxLimit: 4,
                minLimit: 1,
                initialLimit: 4,
                rampUpSuccesses: 1000,
                maxRequestsPerSecond: 20,
                maxBurst: 1);

            var stopwatch = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, 6), TestContext.Current.CancellationToken, async (_, ct) =>
            {
                using var lease = await limiter.AcquireAsync(ct);
                await Task.Delay(5, ct);
            }).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // 6 requests at 20 req/s with burst=1 require 5 intervals (~250ms)
            Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(180), $"Expected pacing delay, elapsed {stopwatch.Elapsed.TotalMilliseconds:F0}ms.");
        }
    }
}
