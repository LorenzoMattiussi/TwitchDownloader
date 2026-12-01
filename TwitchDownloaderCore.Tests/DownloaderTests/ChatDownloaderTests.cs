using TwitchDownloaderCore.TwitchObjects.Gql;

namespace TwitchDownloaderCore.Tests.DownloaderTests
{
    public class ChatDownloaderTests
    {
        [Fact]
        public void IsSoftThrottledEmptyPage_DetectsEmptyEdgesWithNoPagination()
        {
            var comments = new CommentComments
            {
                edges = [],
                pageInfo = new CommentPageInfo { hasNextPage = false, hasPreviousPage = false }
            };

            Assert.True(ChatDownloader.IsSoftThrottledEmptyPage(comments));
        }

        [Fact]
        public void IsSoftThrottledEmptyPage_ReturnsFalseWhenPreviousPageExists()
        {
            var comments = new CommentComments
            {
                edges = [],
                pageInfo = new CommentPageInfo { hasNextPage = false, hasPreviousPage = true }
            };

            Assert.False(ChatDownloader.IsSoftThrottledEmptyPage(comments));
        }

        [Fact]
        public void IsSoftThrottledEmptyPage_ReturnsFalseWhenNextPageExists()
        {
            var comments = new CommentComments
            {
                edges = [],
                pageInfo = new CommentPageInfo { hasNextPage = true, hasPreviousPage = false }
            };

            Assert.False(ChatDownloader.IsSoftThrottledEmptyPage(comments));
        }

        [Fact]
        public void IsSoftThrottledEmptyPage_ReturnsFalseWhenEdgesArePresent()
        {
            var comments = new CommentComments
            {
                edges = [new CommentEdge()],
                pageInfo = new CommentPageInfo { hasNextPage = false, hasPreviousPage = false }
            };

            Assert.False(ChatDownloader.IsSoftThrottledEmptyPage(comments));
        }

        [Fact]
        public void IsSoftThrottledEmptyPage_ReturnsFalseForNullCommentsOrEdges()
        {
            Assert.False(ChatDownloader.IsSoftThrottledEmptyPage(null));
            Assert.False(ChatDownloader.IsSoftThrottledEmptyPage(new CommentComments { edges = null }));
        }

        [Fact]
        public void ChunkProgressTracker_IgnoresOutOfOrderLowerReportsWithinSameChunk()
        {
            var reported = new List<int>();
            var tracker = new ChatDownloader.ChunkProgressTracker(4, reported.Add);

            tracker.Report(0, 80);
            tracker.Report(0, 20);
            tracker.Report(1, 40);
            tracker.Report(0, 60);

            Assert.Equal([20, 20, 30, 30], reported);
            Assert.Equal(30, reported[^1]);
        }

        [Fact]
        public async Task ChunkProgressTracker_ConcurrentReportsAreMonotonicAndReach100()
        {
            const int chunkCount = 32;
            var reported = new List<int>();
            var tracker = new ChatDownloader.ChunkProgressTracker(chunkCount, reported.Add);

            await Parallel.ForEachAsync(Enumerable.Range(0, chunkCount), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (chunkIndex, _) =>
            {
                await Task.Yield();
                for (var p = 1; p <= 99; p += 3)
                {
                    tracker.Report(chunkIndex, p);
                }

                // Simulate a stale lower report arriving late before completion
                tracker.Report(chunkIndex, 10);
                tracker.Report(chunkIndex, 100);
            });

            Assert.NotEmpty(reported);
            for (var i = 1; i < reported.Count; i++)
            {
                Assert.True(reported[i] >= reported[i - 1], $"Progress regressed from {reported[i - 1]} to {reported[i]} at index {i}.");
            }

            Assert.Equal(100, reported[^1]);
        }

        [Fact]
        public void ChunkProgressTracker_EmptyChunkCompletingDirectlyReaches100()
        {
            var reported = new List<int>();
            var tracker = new ChatDownloader.ChunkProgressTracker(2, reported.Add);

            tracker.Report(0, 50);
            tracker.Report(0, 100);
            tracker.Report(1, 100);

            Assert.Equal([25, 50, 100], reported);
        }
    }
}
