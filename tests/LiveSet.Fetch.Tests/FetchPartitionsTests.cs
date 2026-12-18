using System.Security.Claims;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Fetch.Tests;

/// <summary>
/// Which context a shared pull polls as. Each pull holds its own registration on its partition, and every resolve is
/// ordered, so the latest resolve reaches the next poll whatever order creates, discards and closes happen in.
/// </summary>
public sealed class FetchPartitionsTests
{
    private const string Key = "fetch:user:id%3Aada";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static LiveContext Context(string role) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "ada"), new Claim("role", role)], "test")));

    private static string RoleOf(FetchPartitions.Registration registration) => registration.Context.User.FindFirst("role")!.Value;

    [Fact]
    public void AnotherTablesClock_DoesNotStampThisTablesContexts()
    {
        // Two Fetch tables in one scope resolve the same LiveContext, each on its own partitions.
        var mine = new FetchPartitions(_time);
        var busier = new FetchPartitions(_time);
        for (var i = 0; i < 5; i++)
        {
            busier.Offer(Key, Context("other"));
        }

        var editor = Context("editor");
        mine.Offer(Key, editor);
        var first = mine.Open(Key, editor);
        busier.Offer(Key, editor); // the busier table stamps the same context, far ahead of this table's clock

        // A reconnect reopens from the stored context without resolving again; then this table resolves anew.
        var reopened = mine.Open(Key, editor);
        mine.Close(Key, first);
        mine.Offer(Key, Context("member"));
        Assert.Equal("member", RoleOf(reopened));
    }

    [Fact]
    public void ADiscardedCreate_DoesNotUnregisterThePullThatWon()
    {
        var partitions = new FetchPartitions(_time);
        var first = Context("a");
        var second = Context("b");
        partitions.Offer(Key, first);
        partitions.Offer(Key, second);
        var winner = partitions.Open(Key, first);
        var loser = partitions.Open(Key, second); // overlapping create; the share keeps the winner and disposes this one
        partitions.Close(Key, loser);

        partitions.Offer(Key, Context("refreshed"));
        Assert.Equal("refreshed", RoleOf(winner));
    }

    [Fact]
    public void AClosingPreviousPull_DoesNotUnregisterTheNextOne()
    {
        var partitions = new FetchPartitions(_time);
        var old = Context("old");
        partitions.Offer(Key, old);
        var previous = partitions.Open(Key, old);
        var now = Context("new");
        partitions.Offer(Key, now);
        var next = partitions.Open(Key, now); // the previous share entry is gone, but its pull hasn't closed yet
        partitions.Close(Key, previous);

        partitions.Offer(Key, Context("refreshed"));
        Assert.Equal("refreshed", RoleOf(next));
    }

    [Fact]
    public void AResolveBeforeOpen_ReachesTheNextPoll_AndOpenKeepsIt()
    {
        var partitions = new FetchPartitions(_time);
        var started = Context("started");
        partitions.Offer(Key, started);
        partitions.Offer(Key, Context("refreshed")); // a token refresh while the create is still running
        var pull = partitions.Open(Key, started);

        Assert.Equal("refreshed", RoleOf(pull));
    }

    [Fact]
    public void AResolveWhileThePreviousPullCloses_ReachesTheNextPull()
    {
        var partitions = new FetchPartitions(_time);
        var old = Context("old");
        partitions.Offer(Key, old);
        var previous = partitions.Open(Key, old);
        var starting = Context("starting");
        partitions.Offer(Key, starting);
        partitions.Offer(Key, Context("refreshed")); // another scope, which will lease the next pull rather than create
        partitions.Close(Key, previous);
        var next = partitions.Open(Key, starting);

        Assert.Equal("refreshed", RoleOf(next));
    }

    [Fact]
    public void APartitionWithNoPull_IsForgotten()
    {
        var partitions = new FetchPartitions(_time);
        var context = Context("a");
        partitions.Offer(Key, context);
        partitions.Close(Key, partitions.Open(Key, context));
        Assert.Equal(0, partitions.Count);

        // A resolve that no pull picks up is kept only briefly (a create may be about to open one).
        partitions.Offer(Key, Context("b"));
        _time.Advance(FetchPartitions.Grace + TimeSpan.FromSeconds(1));
        partitions.Offer("fetch:user:id%3Aother", Context("c"));
        Assert.Equal(1, partitions.Count);
    }

    [Fact]
    public void ClosingTwice_CountsOnce()
    {
        var partitions = new FetchPartitions(_time);
        var context = Context("a");
        partitions.Offer(Key, context);
        var a = partitions.Open(Key, context);
        var b = partitions.Open(Key, context);
        partitions.Close(Key, a);
        partitions.Close(Key, a);

        partitions.Offer(Key, Context("refreshed"));
        Assert.Equal("refreshed", RoleOf(b));
    }

    [Fact]
    public void Touch_OnLease_UpgradesReopenedPartitionToNewerAcceptedContext()
    {
        var partitions = new FetchPartitions(_time);
        var older = Context("older");
        var newer = Context("newer");
        partitions.Offer(Key, older);
        partitions.Offer(Key, newer);

        // Idle entry is swept after Grace.
        _time.Advance(FetchPartitions.Grace + TimeSpan.FromSeconds(1));
        partitions.Offer("fetch:user:test::::id:other", Context("other"));

        // Older scope reopens the partition; newer scope leases it via Touch().
        var pull = partitions.Open(Key, older);
        Assert.Equal("older", RoleOf(pull));
        partitions.Touch(Key, newer);
        Assert.Equal("newer", RoleOf(pull));
    }
}
