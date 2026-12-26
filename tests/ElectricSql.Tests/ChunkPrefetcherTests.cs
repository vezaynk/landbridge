using System.Text.Json.Nodes;
using ElectricSql.Internal;

namespace ElectricSql.Tests;

public sealed class ChunkPrefetcherTests
{
    private sealed class Tracked : HttpResponseMessage
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingTheRequest_EndsThePrefetchItWaitsFor(bool arrivesAnyway)
    {
        var download = new TaskCompletionSource<HttpResponseMessage>();
        var token = CancellationToken.None;
        using var prefetcher = new ChunkPrefetcher((_, _, ct) =>
        {
            token = ct;
            return download.Task;
        });
        var url = new Uri("http://electric/v1/shape?table=t&offset=-1");
        using var first = new HttpResponseMessage();
        first.Headers.Add("electric-handle", "h");
        first.Headers.Add("electric-offset", "1_0");
        prefetcher.PrefetchAfter(url, first, []);

        using var request = new CancellationTokenSource();
        var taken = prefetcher.TryTake(ChunkPrefetcher.NextChunkUrl(url, first)!, request.Token)!;
        Assert.False(token.IsCancellationRequested);
        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taken);
        Assert.True(token.IsCancellationRequested);

        using var response = new Tracked();
        if (arrivesAnyway)
        {
            download.SetResult(response);
            Assert.True(response.IsDisposed);
        }
        else
        {
            download.SetCanceled(token);
        }
    }

    [Fact]
    public async Task ATransactionIsRememberedThroughABurstOfOthers()
    {
        var tracker = new TxIdTracker();
        for (ulong txid = 1; txid <= 3000; txid++)
        {
            tracker.RecordPending(new ChangeMessage("k", ChangeOperation.Update, [], null, new JsonObject { ["txids"] = new JsonArray(txid) }));
            tracker.CommitBatch();
        }

        await tracker.WaitAsync(1, () => throw new InvalidOperationException("It had to wait."), CancellationToken.None);

        // A seed is part of the page.
        Assert.Equal(256, tracker.Export().TxIds.Count);
    }

    [Fact]
    public async Task CommittingIds_LeavesABatchInProgressAlone()
    {
        var tracker = new TxIdTracker();
        tracker.RecordPending(new ChangeMessage("k", ChangeOperation.Update, [], null, new JsonObject { ["txids"] = new JsonArray(1UL) }));
        var ofTheBatch = tracker.WaitAsync(1, () => System.Reactive.Disposables.Disposable.Empty, CancellationToken.None);
        var other = tracker.WaitAsync(2, () => System.Reactive.Disposables.Disposable.Empty, CancellationToken.None);

        tracker.Commit([2]);
        await other;
        Assert.False(ofTheBatch.IsCompleted);

        tracker.CommitBatch();
        await ofTheBatch;
    }

    [Fact]
    public async Task ResettingTheError_LetsWaitsStartAgain()
    {
        var tracker = new TxIdTracker();
        tracker.Fail(new InvalidOperationException("The stream ended."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tracker.WaitAsync(1, () => throw new NotSupportedException(), CancellationToken.None));

        tracker.ResetError();
        tracker.Commit([1]);
        await tracker.WaitAsync(1, () => throw new NotSupportedException(), CancellationToken.None);
    }

    [Fact]
    public void QueryStrings_ReadAPlusAsASpaceInNamesToo()
    {
        Assert.Equal(
            [("a b", "c d"), ("a b", ""), ("x+y", "1+1")],
            QueryString.Pairs("?a+b=c+d&&a+b&x%2By=1%2B1"));
        Assert.Equal("c d", QueryString.Parse("a+b=c+d")["a b"]);
    }
}
