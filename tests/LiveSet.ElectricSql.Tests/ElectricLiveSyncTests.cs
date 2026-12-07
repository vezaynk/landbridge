using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ElectricSql;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.ElectricSql.Tests;

/// <summary>Connector-level tests (spec §12.5) against <see cref="FakeElectric"/>: no LiveSet core needed.</summary>
public sealed class ElectricLiveSyncTests
{
    private static readonly ShapeDefinition<FakeRunnerRow> Runners = ShapeDefinition.ForTable("runners", typeInfo: TestElectricJsonContext.Default.FakeRunnerRow);

    private static BatchRecorder<FakeRunnerRow, Guid> Recorder(Action<SyncBatch<FakeRunnerRow, Guid>>? beforeApply = null) =>
        new() { SelectKey = r => r.Id, BeforeApply = beforeApply };

    [Fact]
    public async Task InitialSnapshot_IsOneSyncedResetBatch()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var rec = Recorder();
        var first = rec.NextAsync();

        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"), Msg.Insert("r2", b, "beta"));
        var batch = await first;

        Assert.True(batch.IsReset);
        Assert.True(batch.IsSynced);
        Assert.Empty(batch.Deletes);
        Assert.Equal(["alpha", "beta"], batch.Upserts.Select(r => r.Label).Order());
        Assert.Single(rec.Batches);
    }

    [Fact]
    public async Task LaterVersions_AreDeltas_WithMergedPartialUpdatesAndDeletes()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"), Msg.Insert("r2", b, "beta"));
        await first;

        var next = rec.NextAsync();
        electric.Respond(Msg.UpdateStatus("r1", a, "busy"), Msg.Delete("r2", b), Msg.Insert("r3", c, "gamma"));
        var delta = await next;

        Assert.False(delta.IsReset);
        Assert.True(delta.IsSynced);
        Assert.Equal([b], delta.Deletes);
        var updated = Assert.Single(delta.Upserts, r => r.Id == a);
        Assert.Equal(("alpha", "busy"), (updated.Label, updated.Status)); // merged from a partial update
        Assert.Contains(delta.Upserts, r => r.Id == c);
        Assert.Equal(2, delta.Upserts.Count);
        Assert.Equal(new[] { a, c }.Order(), rec.Rows.Keys.Order());
    }

    [Fact]
    public async Task AKeyChangedSeveralTimesInOneVersion_CollapsesToOneEntry_MatchingTheShape()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"), Msg.Insert("r2", b, "beta"));
        await first;

        var next = rec.NextAsync();
        electric.Respond(
            Msg.Insert("r3", c, "gamma"), Msg.UpdateLabel("r3", c, "gamma2"), Msg.UpdateStatus("r3", c, "busy"), // insert then updates
            Msg.Delete("r1", a), Msg.Insert("r1", a, "alpha-again"),                                          // delete then re-insert
            Msg.Insert("r4", d, "delta"), Msg.Delete("r4", d),                                                // insert then delete
            Msg.UpdateLabel("r2", b, "b1"), Msg.Delete("r2", b));                                             // update then delete
        var delta = await next;

        Assert.False(delta.IsReset);
        Assert.Empty(rec.Violations);
        Assert.Equal(2, delta.Upserts.Count);
        Assert.Equal(("gamma2", "busy"), delta.Upserts.Where(r => r.Id == c).Select(r => (r.Label, r.Status)).Single());
        Assert.Equal("alpha-again", delta.Upserts.Single(r => r.Id == a).Label);
        Assert.Contains(b, delta.Deletes);
        Assert.DoesNotContain(a, delta.Deletes);
        Assert.DoesNotContain(d, delta.Deletes); // inserted and deleted within the version: never in the collection

        var shape = client.GetShape(Runners);
        Assert.Equal(shape.CurrentRows.ToDictionary(r => r.Id), rec.Rows);
    }

    // Cursor (PR #393, ElectricLiveSync.cs:260): with a non-unique key selector, a delete must not drop a key another
    // row of the shape still has.
    [Fact]
    public async Task NonUniqueKey_InsertThenDeleteInOneVersion_KeepsTheLiveRow()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, string>(client, Runners, r => r.Label);
        var rec = new BatchRecorder<FakeRunnerRow, string> { SelectKey = r => r.Label };
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        var r1 = Guid.NewGuid();
        electric.Respond(Msg.Insert("r1", r1, "alpha"));
        await first;

        var next = rec.NextAsync();
        electric.Respond(Msg.Insert("r2", Guid.NewGuid(), "alpha"), Msg.Delete("r2", Guid.Empty));
        var delta = await next;

        Assert.DoesNotContain("alpha", delta.Deletes);
        Assert.Equal(r1, rec.Rows["alpha"].Id);
    }

    [Fact]
    public async Task NonUniqueKey_DeletingTheKeptRow_UpsertsTheSurvivor()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, string>(client, Runners, r => r.Label);
        var rec = new BatchRecorder<FakeRunnerRow, string> { SelectKey = r => r.Label };
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        var (r1, r2) = (Guid.NewGuid(), Guid.NewGuid());
        electric.Respond(Msg.Insert("r1", r1, "alpha"), Msg.Insert("r2", r2, "alpha"));
        var reset = await first;
        var kept = Assert.Single(reset.Upserts).Id;
        var keptKey = kept == r1 ? "r1" : "r2";

        var next = rec.NextAsync();
        electric.Respond(Msg.Delete(keptKey, kept));
        var delta = await next;

        Assert.Empty(delta.Deletes);
        var survivor = Assert.Single(delta.Upserts);
        Assert.NotEqual(kept, survivor.Id);
        Assert.Equal(survivor, rec.Rows["alpha"]);
    }

    // Cursor (PR #393, ElectricLiveSync.cs:335): an observer throwing on the first batch of a warm shape leaked the
    // shape observer (Subscribe never got the upstream disposable).
    [Fact]
    public async Task ObserverThrowingOnAWarmShape_FailsTheSubscription_AndReleasesTheShape()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var shape = client.GetShape(Runners);
        var warm = shape.NextStateAsync(s => s.IsUpToDate);
        using (shape.Subscribe(_ => { }))
        {
            electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "alpha"));
            await warm;
        }

        Assert.Equal(0, shape.SubscriberCount);
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var rec = Recorder(_ => throw new InvalidOperationException("observer bug"));

        var sub = sync.Batches.Subscribe(rec);

        Assert.Equal(0, shape.SubscriberCount);
        sub.Dispose();
        Assert.Equal(0, shape.SubscriberCount);
    }

    // Cursor (PR #393, ElectricLiveSync.cs:354): an observer whose OnError rethrows (System.Reactive's
    // Subscribe(onNext)) escaped the warm replay inside Shape.Subscribe, so the shape subscription was never released.
    [Fact]
    public async Task ObserverRethrowingFromOnError_OnAWarmShape_StillReleasesTheShape()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var shape = client.GetShape(Runners);
        var warm = shape.NextStateAsync(s => s.IsUpToDate);
        using (shape.Subscribe(_ => { }))
        {
            electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "alpha"));
            await warm;
        }

        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        IDisposable? sub = null;
        var thrown = Record.Exception(() => sub = sync.Batches.Subscribe(new RethrowingObserver()));

        Assert.Null(thrown);
        sub?.Dispose();
        Assert.Equal(0, shape.SubscriberCount);
    }

    private sealed class RethrowingObserver : IObserver<SyncBatch<FakeRunnerRow, Guid>>
    {
        public void OnNext(SyncBatch<FakeRunnerRow, Guid> value) => throw new InvalidOperationException("observer bug");

        public void OnError(Exception error) => throw error;

        public void OnCompleted()
        {
        }
    }

    [Fact]
    public async Task VersionRule_AppliesChangesOnlyToTheNextVersion_AndRebuildsOtherwise()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var shape = client.GetShape(Runners);
        var v1 = shape.NextStateAsync(s => s.Version == 1);
        electric.Respond(Msg.Insert("r1", a, "alpha"));
        await v1;
        var v2Task = shape.NextStateAsync(s => s.Version == 2);
        electric.Respond(Msg.Insert("r2", b, "beta"));
        var v2 = await v2Task;

        var delta = ElectricLiveSync<FakeRunnerRow, Guid>.ToBatch(v2, last: 1, r => r.Id);
        Assert.False(delta.IsReset);
        Assert.Equal([b], delta.Upserts.Select(r => r.Id));

        // A gap (a version was skipped) or a first state rebuilds from Value.
        foreach (var last in new long[] { 0, -1, 2, 5 })
        {
            var rebuilt = ElectricLiveSync<FakeRunnerRow, Guid>.ToBatch(v2, last, r => r.Id);
            Assert.True(rebuilt.IsReset);
            Assert.Equal(new[] { a, b }.Order(), rebuilt.Upserts.Select(r => r.Id).Order());
        }
    }

    [Fact]
    public async Task ASubscriptionStartingOnALaterVersion_BeginsWithAReset_NotThatVersionsChanges()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var shape = client.GetShape(Runners);
        using var keepAlive = shape.Subscribe(_ => { });
        var v2 = shape.NextStateAsync(s => s.Version == 2);
        electric.Respond(Msg.Insert("r1", a, "alpha"));
        electric.Respond(Msg.Insert("r2", b, "beta"));
        await v2;

        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        var batch = await first;

        // Version 2's Changes hold only r2; the replayed state must not be applied as a delta.
        Assert.True(batch.IsReset);
        Assert.Equal(new[] { a, b }.Order(), batch.Upserts.Select(r => r.Id).Order());
    }

    [Fact]
    public async Task MustRefetch_EmitsOneResetWithTheNewRows_AndNoEmptyIntermediateBatch()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"));
        await first;

        var next = rec.NextAsync();
        electric.Respond409("h2");
        electric.Respond("h2", upToDate: true, Msg.Insert("r1", a, "alpha"), Msg.Insert("r2", b, "beta"));
        var reset = await next;

        Assert.True(reset.IsReset);
        Assert.True(reset.IsSynced);
        Assert.Equal(new[] { a, b }.Order(), reset.Upserts.Select(r => r.Id).Order());
        Assert.Equal(2, rec.Batches.Count);
        Assert.Equal(new[] { a, b }.Order(), rec.Rows.Keys.Order());
    }

    [Fact]
    public async Task Resubscribing_AfterTheShapeWasEvicted_ObservesTheRecreatedShape_FromAReset()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        var rec1 = Recorder();
        var first = rec1.NextAsync();
        var sub1 = sync.Batches.Subscribe(rec1);
        electric.Respond(Msg.Insert("r1", a, "alpha"));
        electric.Respond(Msg.Insert("r2", b, "beta"));
        await first;
        var shape1 = client.GetShape(Runners);
        await TestExtensions.WaitUntilAsync(() => shape1.Current.Version == 2);
        sub1.Dispose();

        Assert.True(await client.EvictAsync(Runners));

        // The re-created shape restarts at version 1: a version number from the old instance must not be compared.
        var rec2 = Recorder();
        var again = rec2.NextAsync();
        using var sub2 = sync.Batches.Subscribe(rec2);
        electric.Respond("h3", upToDate: true, Msg.Insert("r2", b, "beta2"));
        var batch = await again;

        Assert.NotSame(shape1, client.GetShape(Runners));
        Assert.True(batch.IsReset);
        Assert.Equal(["beta2"], batch.Upserts.Select(r => r.Label));
    }

    [Fact]
    public async Task ATableKeyedByAMutableColumn_DeletesTheOldKey_WhenTheColumnChanges()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, string>(client, Runners, r => r.Label);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var rec = new BatchRecorder<FakeRunnerRow, string> { SelectKey = r => r.Label };
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"), Msg.Insert("r2", b, "beta"));
        await first;

        var next = rec.NextAsync();
        electric.Respond(Msg.UpdateLabel("r1", a, "renamed"), Msg.UpdateStatus("r2", b, "busy"));
        var delta = await next;

        Assert.Equal(["alpha"], delta.Deletes);
        Assert.Equal(["beta", "renamed"], delta.Upserts.Select(r => r.Label).Order());
        Assert.Equal(["beta", "renamed"], rec.Rows.Keys.Order());

        // Two rows swapping key values in one version: each key is an upsert, never also a delete.
        next = rec.NextAsync();
        electric.Respond(Msg.UpdateLabel("r1", a, "beta"), Msg.UpdateLabel("r2", b, "renamed"));
        delta = await next;
        Assert.Empty(rec.Violations);
        Assert.Empty(delta.Deletes);
        Assert.Equal(b, rec.Rows["renamed"].Id);
        Assert.Equal(a, rec.Rows["beta"].Id);
    }

    [Fact]
    public async Task FenceWait_CompletesOnlyAfterTheSubscriberHasAppliedTheBatchCarryingTheTxId()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var applying = 0;

        // A slow subscriber: if the fence were resolved before (or concurrently with) delivery, the continuation
        // would observe the row missing.
        var rec = Recorder(_ =>
        {
            Interlocked.Increment(ref applying);
            Thread.Sleep(150);
        });
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"));
        await first;

        var wait = sync.WaitForTxAsync(900, TimeSpan.FromSeconds(5));
        Assert.False(wait.IsCompleted);
        electric.Respond(Msg.Insert("r_other", Guid.NewGuid(), "other", txids: 901), Msg.Insert("r2", b, "committed", txids: 900));

        await wait;
        Assert.True(rec.Rows.ContainsKey(b), "The fence completed before the subscriber received the batch.");
        Assert.Equal(2, Volatile.Read(ref applying));

        // Already-seen txids resolve immediately.
        await sync.WaitForTxAsync(901, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task FenceWait_ThrowsTimeoutException_AfterTheTimeout_AndReleasesTheShape()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var time = new FakeTimeProvider();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id, timeProvider: time);
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "alpha"));
        await first;
        var shape = client.GetShape(Runners);
        var baseline = shape.SubscriberCount;

        var wait = sync.WaitForTxAsync(999, TimeSpan.FromSeconds(15));
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(14));
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<TimeoutException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        await TestExtensions.WaitUntilAsync(() => shape.SubscriberCount == baseline);

        // The caller's own cancellation stays a cancellation.
        using var cts = new CancellationTokenSource();
        var cancelled = sync.WaitForTxAsync(998, TimeSpan.FromSeconds(15), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
    }

    [Fact]
    public async Task FenceWait_ResolvesFromSnapshotVisibility_ForAWriteCommittedBeforeTheSnapshot()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "alpha"), Msg.SnapshotEnd(747, 747));
        await first;

        // Snapshot rows carry no txids; 700 < xmin is visible in the snapshot.
        await sync.WaitForTxAsync(700, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FenceWait_ResolvesFromTheNewSnapshot_WhenTheWriteLandedBeforeA409()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var a = Guid.NewGuid();
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", a, "alpha"), Msg.SnapshotEnd(100, 100));
        await first;

        var wait = sync.WaitForTxAsync(720, TimeSpan.FromSeconds(5));
        Assert.False(wait.IsCompleted);
        electric.Respond409("h2");
        electric.Respond("h2", upToDate: true, Msg.Insert("r1", a, "alpha-720"), Msg.SnapshotEnd(747, 747));

        await wait;
        Assert.True(rec.Batches is [_, { IsReset: true }], "The fence completed before the reset batch was delivered.");
        Assert.Equal("alpha-720", rec.Rows[a].Label);
    }

    [Fact]
    public async Task ShapeError_StopsTheBatchStream_WithOnError()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var rec = Recorder();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(async ctx =>
        {
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"message":"bad where"}""");
        });

        await TestExtensions.WaitUntilAsync(() => rec.Error is not null);
        Assert.IsType<ElectricFetchException>(rec.Error);
    }

    [Fact]
    public async Task AThrowingKeySelector_StopsTheBatchStream_WithOnError()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, _ => throw new InvalidOperationException("boom"));
        var rec = Recorder();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "alpha"));

        await TestExtensions.WaitUntilAsync(() => rec.Error is not null);
        Assert.Equal("boom", rec.Error!.Message);
        await TestExtensions.WaitUntilAsync(() => client.GetShape(Runners).SubscriberCount == 0);
    }

    [Fact]
    public async Task Dispose_CompletesSubscribers_AndDetachesFromTheShape()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "alpha"));
        await first;
        var shape = client.GetShape(Runners);
        Assert.Equal(1, shape.SubscriberCount);

        await sync.DisposeAsync();

        Assert.True(rec.Completed);
        Assert.Equal(0, shape.SubscriberCount);
        var late = Recorder();
        using var lateSub = sync.Batches.Subscribe(late);
        Assert.IsType<ObjectDisposedException>(late.Error);
    }

    [Fact]
    public async Task Requests_UseTheHttpClientsConfiguredVersion()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        await using var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("http://localhost") });
        await using var sync = new ElectricLiveSync<FakeRunnerRow, Guid>(client, Runners, r => r.Id);
        var rec = Recorder();
        var first = rec.NextAsync();
        using var sub = sync.Batches.Subscribe(rec);
        await first;
        await TestExtensions.WaitUntilAsync(() => handler.Versions.Count >= 2);

        Assert.All(handler.Versions, v => Assert.Equal((HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact), v));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(Version, HttpVersionPolicy)> Versions { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Versions.Enqueue((request.Version, request.VersionPolicy));
            if (Versions.Count > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"[{FakeElectric.UpToDate}]", Encoding.UTF8, "application/json"),
            };
            response.Headers.Add("electric-handle", "h1");
            response.Headers.Add("electric-offset", "0_0");
            response.Headers.Add("electric-schema", FakeElectric.RunnerSchema);
            return response;
        }
    }
}
