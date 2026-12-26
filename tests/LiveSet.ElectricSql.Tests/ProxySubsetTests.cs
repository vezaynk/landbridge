using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicData;
using ElectricSql;
using ElectricSql.AspNetCore;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveSet.ElectricSql.Tests;

/// <summary>
/// On-demand LiveSet tables talking to Electric through the real <c>MapElectricShapes</c> proxy, which accepts only
/// subset snapshots with a limit no greater than its <see cref="ElectricSubsetPolicy.MaxLimit"/>. The Electric behind it
/// evaluates each subset (filter, order, limit, offset) against in-memory rows, so results are checked end to end.
/// </summary>
public sealed class ProxySubsetTests
{
    private static readonly ShapeDefinition<FakeRunnerRow> Runners =
        ShapeDefinition.ForTable("runners", typeInfo: TestElectricJsonContext.Default.FakeRunnerRow);

    private static readonly ShapeDefinition<FakeSessionRow> Sessions =
        ShapeDefinition.ForTable("sessions", typeInfo: TestElectricJsonContext.Default.FakeSessionRow);

    /// <summary>Rows whose key (<c>int8</c>) and <c>seen_at</c> (<c>timestamptz</c>) Electric's parsers deliver typed.</summary>
    private static readonly ShapeDefinition<TypedRow> Typed =
        ShapeDefinition.ForTable("typed", typeInfo: TestElectricJsonContext.Default.TypedRow);

    public sealed record SessionView(Guid Id, string Title, string? RunnerLabel);

    /// <summary>Ten runners: active_count 0..9, even counts busy, odd idle.</summary>
    private static List<FakeRunnerRow> TenRunners() =>
        [.. Enumerable.Range(0, 10).Select(i => new FakeRunnerRow(Id(i), $"runner-{i}", i % 2 == 0 ? "busy" : "idle", i))];

    [Fact]
    public async Task OrderBy_and_Take_within_the_proxy_limit_loads_in_one_request()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var cache = rig.RunnerTable.OrderBy(r => r.ActiveCount).Take(3).AsObservableCache();

        await rig.WaitForAsync(() => cache.Count == 3);
        Assert.Equal([0, 1, 2], cache.Items.Select(r => r.ActiveCount).Order());
        Assert.Equal(3, Assert.Single(rig.Electric.SubsetRequests).Limit);
    }

    [Fact]
    public async Task Where_without_Take_loads_every_matching_row()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var cache = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();

        await rig.WaitForAsync(() => cache.Count == 5);
        Assert.Equal([0, 2, 4, 6, 8], cache.Items.Select(r => r.ActiveCount).Order());
        rig.AssertEveryUpstreamSubsetWithinLimit();
    }

    [Fact]
    public async Task Skip_without_Take_loads_every_row_after_the_offset()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var cache = rig.RunnerTable.OrderBy(r => r.ActiveCount).Skip(3).AsObservableCache();

        await rig.WaitForAsync(() => cache.Count == 7);
        Assert.Equal([3, 4, 5, 6, 7, 8, 9], cache.Items.Select(r => r.ActiveCount).Order());
        rig.AssertEveryUpstreamSubsetWithinLimit();
    }

    [Fact]
    public async Task Take_with_a_client_only_filter_loads_the_right_top_rows()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var cache = rig.RunnerTable.Filter(r => r.ActiveCount % 4 == 0).OrderByDescending(r => r.ActiveCount).Take(2).AsObservableCache();

        await rig.WaitForAsync(() => cache.Count == 2);
        Assert.Equal([4, 8], cache.Items.Select(r => r.ActiveCount).Order());
        rig.AssertEveryUpstreamSubsetWithinLimit();
    }

    [Fact]
    public async Task Join_against_an_on_demand_parent_resolves_every_parent()
    {
        var runners = TenRunners();
        var sessions = Enumerable.Range(0, 6).Select(i => new FakeSessionRow(Id(100 + i), Id(i * 2 % 10), $"session-{i}")).ToList();
        await using var rig = await Rig.StartAsync(runners, sessions);
        using var cache = rig.SessionTable
            .LeftJoin(rig.RunnerTable, s => s.RunnerId, (s, r) => new SessionView(s.Id, s.Title, r?.Label))
            .AsObservableCache();

        await rig.WaitForAsync(() => cache.Count == 6 && cache.Items.All(v => v.RunnerLabel is not null));
        Assert.Equal(sessions.Select(s => $"runner-{runners.Single(r => r.Id == s.RunnerId).ActiveCount}").Order(), cache.Items.Select(v => v.RunnerLabel!).Order());
        rig.AssertEveryUpstreamSubsetWithinLimit();
    }

    [Fact]
    public async Task Take_above_the_proxy_limit_pages_and_keeps_ties_in_order()
    {
        // 20 runners with active_count 0..6 in runs of three, so ties straddle page boundaries.
        var runners = Enumerable.Range(0, 20).Select(i => new FakeRunnerRow(Id(i), $"runner-{i}", "busy", i / 3)).ToList();
        await using var rig = await Rig.StartAsync(runners, maxLimit: 3, client: o => o.SubsetPageSize = 3);
        using var cache = rig.RunnerTable.OrderByDescending(r => r.ActiveCount).Take(7).AsObservableCache();

        var expected = runners.OrderByDescending(r => r.ActiveCount).ThenBy(r => r.Id).Take(7).Select(r => r.Id).ToHashSet();
        await rig.WaitForAsync(() => cache.Count == 7);
        Assert.True(expected.SetEquals(cache.Keys), $"expected [{string.Join(",", expected)}] got [{string.Join(",", cache.Keys)}]");
        rig.AssertEveryUpstreamSubsetWithinLimit();
        Assert.Equal([3, 3, 1], rig.Electric.SubsetRequests.Select(r => r.Limit ?? 0));
    }

    [Fact]
    public async Task Live_changes_between_pages_end_in_the_right_rows()
    {
        // Twelve busy runners with ids 10, 20, ..., 120, fetched three per page.
        var runners = Enumerable.Range(1, 12).Select(i => new FakeRunnerRow(Id(i * 10), $"runner-{i * 10}", "busy", i)).ToList();
        await using var rig = await Rig.StartAsync(runners, maxLimit: 3, client: o => o.SubsetPageSize = 3);
        var table = rig.Electric.RunnersTable;
        Dictionary<string, object?> Row(int n, string label, string status) =>
            SubsetElectric.Runner(new FakeRunnerRow(Id(n), label, status, n));

        // While the second page is being served, change rows on both sides of the cursor.
        rig.Electric.OnSnapshotServed = page =>
        {
            if (page != 1)
            {
                return;
            }

            table.Change(Id(20), Row(20, "renamed-20", "busy"));  // already loaded: new label
            table.Change(Id(30), Row(30, "runner-30", "idle"));   // already loaded: leaves the filter
            table.Change(Id(15), Row(15, "inserted-15", "busy")); // inserted behind the cursor
            table.Change(Id(110), null);                          // not loaded yet: deleted
            table.Change(Id(100), Row(100, "runner-100", "idle")); // not loaded yet: leaves the filter
        };

        using var cache = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();

        var expected = new HashSet<Guid>([.. new[] { 10, 15, 20, 40, 50, 60, 70, 80, 90, 120 }.Select(Id)]);
        await rig.WaitForAsync(() => expected.SetEquals(cache.Keys) && cache.Lookup(Id(20)).Value.Label == "renamed-20");
        Assert.Equal("inserted-15", cache.Lookup(Id(15)).Value.Label);
        rig.AssertEveryUpstreamSubsetWithinLimit();
        Assert.True(rig.Electric.SubsetRequests.Count >= 4, $"expected at least 4 pages, got {rig.Electric.SubsetRequests.Count}");
    }

    [Fact]
    public async Task The_shared_stream_starts_at_the_end_of_the_log()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        rig.Electric.RunnersTable.Patch(Id(0), 40, ("label", "history"));

        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => busy.Count == 5);

        Assert.Equal("now", rig.LogOffsets[0]);
        Assert.DoesNotContain("-1", rig.LogOffsets);
        rig.Electric.RunnersTable.Patch(Id(0), 41, ("label", "live"));
        await rig.WaitForAsync(() => busy.Lookup(Id(0)).Value.Label == "live");
    }

    [Fact]
    public async Task An_edit_a_snapshot_already_contains_is_confirmed()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        rig.Electric.VisibleBelow = 100;

        // The snapshot has transaction 50, so the stream drops its change; the change's id must still count.
        rig.Electric.OnSnapshotServed = _ => rig.Electric.RunnersTable.Patch(Id(0), 50, ("label", "mine"));
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();

        await rig.Coordinator.WaitForTxAsync(50, TimeSpan.FromSeconds(5), default);
        Assert.Equal(5, busy.Count);
        Assert.DoesNotContain("-1", rig.LogOffsets);
    }

    [Fact]
    public async Task An_edit_committed_before_the_stream_connected_is_confirmed_from_history()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        rig.Electric.RunnersTable.Patch(Id(0), 60, ("label", "mine"));
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => busy.Count == 5);
        Assert.DoesNotContain("-1", rig.LogOffsets);

        await rig.Coordinator.WaitForTxAsync(60, TimeSpan.FromSeconds(5), default);
        Assert.Contains("-1", rig.LogOffsets);
        Assert.True(rig.Coordinator.IsDeliveringOrSeen(60));

        // Still confirmed after more changes than the streams remember, without downloading the history again.
        for (var i = 0; i < 4200; i++)
        {
            rig.Electric.RunnersTable.Patch(Id(0), 1000 + (ulong)i, ("label", $"later {i}"));
        }

        await rig.Coordinator.WaitForTxAsync(5199, TimeSpan.FromSeconds(5), default);
        Assert.False(rig.Coordinator.IsDeliveringOrSeen(60));
        await rig.Coordinator.WaitForTxAsync(60, TimeSpan.FromSeconds(5), default);
        await Assert.ThrowsAsync<TimeoutException>(() => rig.Coordinator.WaitForTxAsync(999, TimeSpan.FromSeconds(2), default));
        Assert.Single(rig.LogOffsets, "-1");
    }

    [Fact]
    public async Task An_edit_the_stream_has_yet_to_deliver_is_not_confirmed_from_history()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => busy.Count == 5);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Electric.HoldLive = release.Task;
        rig.Electric.RunnersTable.Patch(Id(0), 80, ("label", "slow"));
        var wait = rig.Coordinator.WaitForTxAsync(80, TimeSpan.FromSeconds(10), default);
        await rig.WaitForAsync(() => rig.LogOffsets.Contains("-1"));
        await Task.Delay(1500); // Long enough to read the history and look in it again.
        Assert.False(wait.IsCompleted);

        release.SetResult();
        await wait;
        Assert.Equal("slow", busy.Lookup(Id(0)).Value.Label);
    }

    [Fact]
    public async Task A_history_read_that_failed_is_tried_again()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        rig.Electric.RunnersTable.Patch(Id(0), 60, ("label", "mine"));
        rig.Electric.RefuseHistory = 1;
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => busy.Count == 5);

        await rig.Coordinator.WaitForTxAsync(60, TimeSpan.FromSeconds(8), default);
        Assert.Equal(2, rig.LogOffsets.Count(offset => offset == "-1"));
    }

    [Fact]
    public async Task Edits_that_cannot_change_a_subsets_rows_do_not_reload_it()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        var topQuery = rig.RunnerTable.Where(r => r.Status == "busy").OrderBy(r => r.ActiveCount).ThenBy(r => r.Id).Take(3);
        using var top = topQuery.AsObservableCache();

        // The first query's rows can fill the second before its own load is done, so counting rows isn't enough.
        await rig.WaitForAsync(() => busy.Count == 5 && top.Count == 3
            && rig.Electric.SubsetRequests.Count == 2 && topQuery.Sources.All(source => source.IsSynced));
        var before = rig.Electric.SubsetRequests.Count;

        // Runner 1 is idle, so neither query holds it. The edit to runner 0, which both hold, marks the end of the log.
        for (var i = 0; i < 5; i++)
        {
            rig.Electric.RunnersTable.Patch(Id(1), 70, ("label", $"note {i}"));
        }

        rig.Electric.RunnersTable.Patch(Id(0), 71, ("label", "seen"));
        await rig.WaitForAsync(() => busy.Lookup(Id(0)).Value.Label == "seen");
        await Task.Delay(100);
        Assert.InRange(rig.Electric.SubsetRequests.Count - before, 0, 1); // the window reloads for its own row only

        // Columns the queries use still bring the row in.
        rig.Electric.RunnersTable.Patch(Id(1), 72, ("status", "busy"));
        await rig.WaitForAsync(() => busy.Lookup(Id(1)).HasValue && top.Lookup(Id(1)).HasValue);
        Assert.Equal("note 4", busy.Lookup(Id(1)).Value.Label);
    }

    [Fact]
    public async Task An_edit_to_a_row_still_loading_is_not_lost()
    {
        await using var rig = await Rig.StartAsync(TenRunners());

        // The snapshot carries runner 0's old label, and the edit can arrive before the snapshot's rows are in place.
        rig.Electric.OnSnapshotServed = mark =>
        {
            if (mark == 0)
            {
                rig.Electric.RunnersTable.Patch(Id(0), 80, ("label", "new"));
            }
        };
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => busy.Count == 5 && busy.Lookup(Id(0)).Value.Label == "new");
    }

    [Fact]
    public async Task Opening_another_subset_keeps_changes_the_first_one_still_needs()
    {
        await using var rig = await Rig.StartAsync(TenRunners());
        using var busy = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => busy.Count == 5);

        // Commit a busy runner while the idle subset's snapshot is in flight: that snapshot doesn't include it.
        rig.Electric.OnSnapshotServed = _ => rig.Electric.RunnersTable.Change(Id(50), SubsetElectric.Runner(new FakeRunnerRow(Id(50), "new", "busy", 50)));
        using var idle = rig.RunnerTable.Where(r => r.Status == "idle").AsObservableCache();

        await rig.WaitForAsync(() => idle.Count == 5 && busy.Lookup(Id(50)).HasValue);
    }

    [Fact]
    public async Task Switching_to_another_subset_does_not_wait_for_the_next_long_poll()
    {
        // The fake's long poll never returns on its own, so a subset that waits for it never loads.
        await using var rig = await Rig.StartAsync(TenRunners());
        var first = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => first.Count == 5);
        first.Dispose();

        using var second = rig.RunnerTable.Where(r => r.Status == "idle").AsObservableCache();
        await rig.WaitForAsync(() => second.Count == 5);
    }

    [Fact]
    public async Task A_paged_reload_drops_rows_that_no_longer_match()
    {
        // Six busy runners (10..60) and one idle (70), three per page.
        var runners = Enumerable.Range(1, 7).Select(i => new FakeRunnerRow(Id(i * 10), $"runner-{i * 10}", i == 7 ? "idle" : "busy", i)).ToList();
        await using var rig = await Rig.StartAsync(runners, maxLimit: 3, client: o => o.SubsetPageSize = 3);
        var table = rig.Electric.RunnersTable;
        using var cache = rig.RunnerTable.Where(r => r.Status == "busy").AsObservableCache();
        await rig.WaitForAsync(() => cache.Count == 6);
        var firstLoadRequests = rig.Electric.SubsetRequests.Count;

        // 40 stops matching without a live message reaching the client, so only the reload can find out.
        table.Put(SubsetElectric.Runner(new FakeRunnerRow(Id(40), "runner-40", "idle", 4)));

        // An update to a row the client never loaded (70 turns busy) makes every subset reload.
        table.Change(Id(70), SubsetElectric.Runner(new FakeRunnerRow(Id(70), "runner-70", "busy", 7)));

        var expected = new HashSet<Guid>([.. new[] { 10, 20, 30, 50, 60, 70 }.Select(Id)]);
        await rig.WaitForAsync(() => expected.SetEquals(cache.Keys));
        Assert.True(rig.Electric.SubsetRequests.Count >= firstLoadRequests + 3, "the reload should have been paged");
        rig.AssertEveryUpstreamSubsetWithinLimit();
    }

    [Fact]
    public void Pager_continues_after_the_last_row_honouring_direction_and_nulls()
    {
        var subset = new SubsetParams
        {
            WhereExpr = SubsetExpression.Eq(SubsetExpression.Column("status"), SubsetExpression.Param(1)),
            Params = ["busy"],
            OrderByExpr = [new SubsetOrderBy("active_count", SortDirection.Descending, NullsOrder.Last)],
            Limit = 5,
        };

        var pager = ElectricSubsetPager.TryCreate(subset, "id", pageSize: 2)!;
        Assert.Equal(2, pager.First.Limit);
        Assert.Equal("\"active_count\" DESC NULLS LAST, \"id\" NULLS FIRST", SubsetOrderBy.ToSql(pager.First.OrderByExpr!));

        Assert.True(pager.TryNext([Row("a", 9), Row("b", 7)], out var second));
        Assert.Equal(2, second.Limit);
        Assert.Null(second.Offset);
        Assert.Equal(
            """("status" = $1) AND ((("active_count" < $2) OR ("active_count" IS NULL)) OR (("active_count" = $3) AND ("id" > $4)))""",
            second.WhereExpr!.ToSql());
        Assert.Equal(["busy", "7", "7", "b"], second.Params);

        // A null in a NULLS LAST column: only later nulls, by key, can follow.
        Assert.True(pager.TryNext([Row("c", 5), Row("d", null)], out var third));
        Assert.Equal(1, third.Limit); // 5 requested, 4 fetched
        Assert.Equal("""("status" = $1) AND (("active_count" IS NULL) AND ("id" > $2))""", third.WhereExpr!.ToSql());

        Assert.False(pager.TryNext([Row("e", null)], out _)); // the limit is reached
    }

    [Fact]
    public void Pager_stops_on_a_short_page_and_leaves_small_or_unpageable_requests_alone()
    {
        var unbounded = ElectricSubsetPager.TryCreate(new SubsetParams(), "id", pageSize: 2)!;
        Assert.Equal("\"id\" NULLS FIRST", SubsetOrderBy.ToSql(unbounded.First.OrderByExpr!));
        Assert.True(unbounded.TryNext([Row("a", 1), Row("b", 2)], out var next));
        Assert.Equal("\"id\" > $1", next.WhereExpr!.ToSql());
        Assert.False(unbounded.TryNext([Row("c", 3)], out _));

        Assert.Null(ElectricSubsetPager.TryCreate(new SubsetParams { Limit = 2, OrderByExpr = [new SubsetOrderBy("id")] }, "id", 2));
        Assert.Null(ElectricSubsetPager.TryCreate(new SubsetParams(), keyColumn: null, 2));
        Assert.Null(ElectricSubsetPager.TryCreate(new SubsetParams(), "id", pageSize: null));
        Assert.Null(ElectricSubsetPager.TryCreate(new SubsetParams { Where = "raw = 1" }, "id", 2));
    }

    private static ChangeMessage Row(string id, int? activeCount) => new(
        id,
        ChangeOperation.Insert,
        new JsonObject { ["id"] = id, ["active_count"] = activeCount?.ToString(CultureInfo.InvariantCulture) },
        null,
        []);

    [Fact]
    public async Task Paging_continues_on_parser_typed_timestamp_and_bigint_columns()
    {
        // seen_at reaches the client as DateTimeOffset and id as long; rows 3 and 4 tie on seen_at across a page boundary.
        var start = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_560);
        var typed = Enumerable.Range(1, 9)
            .Select(i => new TypedRow(i, i % 2 == 0, start.AddSeconds(i == 4 ? 3 : i), [], []))
            .ToList();
        await using var rig = await Rig.StartAsync([], maxLimit: 3, client: o => o.SubsetPageSize = 3, typed: typed);
        using var cache = rig.TypedTable.OrderBy(r => r.SeenAt).Take(7).AsObservableCache();

        var expected = typed.OrderBy(r => r.SeenAt).ThenBy(r => r.Id).Take(7).Select(r => r.Id).ToHashSet();
        await rig.WaitForAsync(() => cache.Count == 7);
        Assert.True(expected.SetEquals(cache.Keys), $"expected [{string.Join(",", expected)}] got [{string.Join(",", cache.Keys)}]");
        Assert.Equal([3, 3, 1], rig.Electric.SubsetRequests.Where(r => r.Table == "typed").Select(r => r.Limit ?? 0));
    }

    [Fact]
    public void Pager_formats_parser_typed_timestamps_as_text_Postgres_reads_back()
    {
        var subset = new SubsetParams
        {
            OrderByExpr =
            [
                new SubsetOrderBy("seen_at", SortDirection.Ascending, NullsOrder.First),
                new SubsetOrderBy("local_at", SortDirection.Ascending, NullsOrder.First),
            ],
            Limit = 4,
        };
        var pager = ElectricSubsetPager.TryCreate(subset, "id", pageSize: 2)!;

        // Exactly the values ShapeStream hands over: the client's own parsers turn Postgres text into typed JSON values.
        JsonObject Typed(long id, string seenAt, string localAt) => new()
        {
            ["id"] = JsonValue.Create(id),
            ["seen_at"] = PgParsers.TimestampWithTimeZone(seenAt, null!),
            ["local_at"] = PgParsers.Timestamp(localAt, null!),
        };

        var first = Typed(1, "2026-01-01 10:00:00+00", "2026-01-01 10:00:00");
        var last = Typed(2, "2026-01-01 10:00:00.123456+00", "2026-01-01 09:30:00.5");
        Assert.True(pager.TryNext([new(first["id"]!.ToString(), ChangeOperation.Insert, first, null, []), new("2", ChangeOperation.Insert, last, null, [])], out var next));

        // Continuation: seen_at > $1, or seen_at = $2 and local_at > $3, or (that seen_at and) local_at = $4 and id > $5.
        Assert.Equal(
            ["2026-01-01T10:00:00.1234560+00:00", "2026-01-01T10:00:00.1234560+00:00", "2026-01-01T09:30:00.5000000", "2026-01-01T09:30:00.5000000", "2"],
            next.Params);
        Assert.Equal(
            DateTimeOffset.Parse("2026-01-01 10:00:00.123456+00", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(next.Params![0], CultureInfo.InvariantCulture));
    }

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    [Fact]
    public async Task ProgressiveTable_WorksThroughOneProxyEntry_ForItsSubsetsAndItsFullShape()
    {
        var rows = Enumerable.Range(1, 5).Select(n => new FakeRunnerRow(Id(n), "r" + n, n == 1 ? "idle" : "busy", n)).ToArray();
        await using var rig = await Rig.StartAsync(rows, progressive: true);
        using var idle = rig.RunnerTable.Where(r => r.Status == "idle").AsObservableCache();
        using var all = rig.RunnerTable.Query().AsObservableCache();

        await rig.WaitForAsync(() => idle.Count == 1 && all.Count == 5 && ((ILiveStatus)rig.RunnerTable).IsSynced);
        Assert.DoesNotContain(rig.ProxyResponses, r => r.Contains("-> 403", StringComparison.Ordinal));
    }

    /// <summary>A LiveSet scope whose Electric client goes through the proxy to <see cref="SubsetElectric"/>.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly SubsetElectric _electric;
        private readonly WebApplication _proxy;
        private readonly ElectricClient _client;
        private readonly ServiceProvider _services;
        private readonly AsyncServiceScope _scope;

        private Rig(SubsetElectric electric, WebApplication proxy, ElectricClient client, ServiceProvider services)
        {
            _electric = electric;
            _proxy = proxy;
            _client = client;
            _services = services;
            _scope = services.CreateAsyncScope();
        }

        public SubsetElectric Electric => _electric;

        public int MaxLimit { get; private init; }

        private RecordingHandler Responses { get; init; } = null!;

        public IReadOnlyList<string> ProxyResponses => Responses.Log;

        /// <summary>The offsets the client has asked the log for, in order.</summary>
        public IReadOnlyList<string> LogOffsets =>
            [.. Responses.Log.Select(l => System.Text.RegularExpressions.Regex.Match(l, "^GET (?!.*subset__).*[?&]offset=([^& ]+)")).Where(m => m.Success).Select(m => m.Groups[1].Value)];

        public ElectricSubsetCoordinator<FakeRunnerRow, Guid> Coordinator =>
            ElectricSubsetCoordinator<FakeRunnerRow, Guid>.GetOrCreate(_client, Runners.Options, Runners.TypeInfo!, static r => r.Id, TimeProvider.System);

        public ILiveTable<FakeRunnerRow, Guid> RunnerTable => _scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        public ILiveTable<FakeSessionRow, Guid> SessionTable => _scope.ServiceProvider.GetRequiredService<ILiveTable<FakeSessionRow, Guid>>();

        public ILiveTable<TypedRow, long> TypedTable => _scope.ServiceProvider.GetRequiredService<ILiveTable<TypedRow, long>>();

        public static async Task<Rig> StartAsync(
            IEnumerable<FakeRunnerRow> runners,
            IEnumerable<FakeSessionRow>? sessions = null,
            int maxLimit = 1_000,
            Action<ElectricClientOptions>? client = null,
            IEnumerable<TypedRow>? typed = null,
            bool progressive = false)
        {
            var electric = await SubsetElectric.StartAsync(runners, sessions ?? [], typed ?? []);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddElectricSql(o =>
                {
                    o.BaseUri = new Uri("http://localhost");
                    o.Secret = "s3cret";
                })
                .ConfigurePrimaryHttpMessageHandler(electric.Fake.CreateHandler);
            builder.Services.AddElectricShapeProxy();
            var proxy = builder.Build();
            proxy.Use((context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "test"));
                return next(context);
            });
            proxy.MapElectricShapes("/electric/v1/shape", shapes => shapes
                // The client's own definition: allowing subsets also allows the changes-only log on-demand tables stream.
                .Add(Runners, o => o.Subsets = new ElectricSubsetPolicy { MaxLimit = maxLimit })
                .Add(Sessions)
                .Add(ShapeDefinition.Create(Typed.Options with { Log = LogMode.ChangesOnly }, Typed.TypeInfo), o => o.Subsets = new ElectricSubsetPolicy { MaxLimit = maxLimit }));
            await proxy.StartAsync();

            var options = new ElectricClientOptions
            {
                BaseUri = new Uri("http://localhost"),
                ShapePath = "electric/v1/shape",
                TypeInfoResolver = TestElectricJsonContext.Default,
                Backoff = new BackoffOptions { InitialDelay = TimeSpan.FromMilliseconds(10), MaxDelay = TimeSpan.FromMilliseconds(50), MaxRetries = 0 },
            };
            client?.Invoke(options);
            var recorder = new RecordingHandler(proxy.GetTestServer().CreateHandler());
            var electricClient = new ElectricClient(new HttpClient(recorder) { BaseAddress = new Uri("http://localhost") }, options);

            var services = new ServiceCollection();
            services.AddSingleton<IElectricClient>(electricClient);
            services.AddLiveSet()
                .AddTable<FakeRunnerRow, Guid>(r => r.Id, t => _ = progressive ? t.Electric(Runners).Progressive() : t.Electric(Runners).OnDemand())
                .AddTable<FakeSessionRow, Guid>(s => s.Id, t => t.Electric(Sessions))
                .AddTable<TypedRow, long>(r => r.Id, t => t.Electric(Typed).OnDemand());
            return new Rig(electric, proxy, electricClient, services.BuildServiceProvider()) { MaxLimit = maxLimit, Responses = recorder };
        }

        /// <summary>Waits for <paramref name="condition"/>, failing with the subset requests the proxy forwarded or refused.</summary>
        public async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            try
            {
                await TestExtensions.WaitUntilAsync(condition, timeoutMs);
            }
            catch (Exception ex) when (ex is TimeoutException or Xunit.Sdk.XunitException)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Condition not met. Subset requests that reached Electric: [{string.Join("; ", _electric.SubsetRequests)}]. "
                    + $"Proxy responses: [{string.Join("; ", Responses.Log)}]");
            }
        }

        /// <summary>Every subset Electric received carried a limit the proxy allows (so none was silently widened).</summary>
        public void AssertEveryUpstreamSubsetWithinLimit()
        {
            Assert.NotEmpty(_electric.SubsetRequests);
            Assert.All(_electric.SubsetRequests, r => Assert.InRange(r.Limit ?? int.MaxValue, 1, MaxLimit));
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _services.DisposeAsync();
            await _client.DisposeAsync();
            await _proxy.DisposeAsync();
            await _electric.DisposeAsync();
        }
    }

    /// <summary>Records the status of every response the proxy returns, with the problem title for rejections.</summary>
    private sealed class RecordingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly ConcurrentQueue<string> _log = new();

        public IReadOnlyList<string> Log => [.. _log];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var detail = (int)response.StatusCode >= 400 ? " " + await response.Content.ReadAsStringAsync(cancellationToken) : "";
            _log.Enqueue($"{request.Method} {request.RequestUri?.PathAndQuery} -> {(int)response.StatusCode}{detail}");
            return response;
        }
    }

    /// <summary>A value sent to the client exactly as given (for jsonb and array columns the fake doesn't filter on).</summary>
    private sealed record PgText(string Text) : IComparable
    {
        public int CompareTo(object? obj) => string.CompareOrdinal(Text, (obj as PgText)?.Text);
    }

    /// <summary>One subset snapshot request as Electric received it.</summary>
    public sealed record SubsetRequest(string Table, int? Limit, int? Offset, string OrderBy, string Where)
    {
        public override string ToString() => $"{Table} where {Where} order {OrderBy} limit {Limit?.ToString(CultureInfo.InvariantCulture) ?? "none"} offset {Offset?.ToString(CultureInfo.InvariantCulture) ?? "none"}";
    }

    /// <summary>
    /// An Electric that answers subset snapshots by evaluating <c>where_expr</c>, <c>order_by_expr</c>, limit and offset
    /// against its rows, serves full shapes for non-subset tables, and streams appended live changes.
    /// </summary>
    internal sealed class SubsetElectric : IAsyncDisposable
    {
        private const string SessionSchema = """{"id":{"type":"uuid","not_null":true},"runner_id":{"type":"uuid"},"title":{"type":"text"}}""";

        private readonly Dictionary<string, Table> _tables;
        private readonly ConcurrentQueue<SubsetRequest> _requests = new();
        private int _snapshotMark;

        private SubsetElectric(Dictionary<string, Table> tables)
        {
            _tables = tables;
        }

        public FakeElectric Fake { get; private set; } = null!;

        public IReadOnlyList<SubsetRequest> SubsetRequests => [.. _requests];

        /// <summary>Runs after each subset snapshot is computed and before it is sent; the argument is its 0-based number.</summary>
        public Action<int>? OnSnapshotServed { get; set; }

        /// <summary>Holds back answers to live log requests until it completes.</summary>
        public Task HoldLive { get; set; } = Task.CompletedTask;

        /// <summary>How many requests for the log's history to refuse.</summary>
        public int RefuseHistory;

        /// <summary>Snapshots report transactions below this id as visible to them.</summary>
        public ulong VisibleBelow { get; set; } = 1;

        public Table RunnersTable => _tables["runners"];

        private const string TypedSchema =
            """{"id":{"type":"int8","not_null":true},"enabled":{"type":"bool"},"seen_at":{"type":"timestamptz"},"meta":{"type":"jsonb"},"scores":{"type":"int4","dims":1}}""";

        public static async Task<SubsetElectric> StartAsync(IEnumerable<FakeRunnerRow> runners, IEnumerable<FakeSessionRow> sessions, IEnumerable<TypedRow> typed)
        {
            var runnerTable = new Table("runners", FakeElectric.RunnerSchema, "h-runners");
            foreach (var r in runners)
            {
                runnerTable.Put(Runner(r));
            }

            var sessionTable = new Table("sessions", SessionSchema, "h-sessions");
            foreach (var s in sessions)
            {
                sessionTable.Put(Session(s));
            }

            var typedTable = new Table("typed", TypedSchema, "h-typed");
            foreach (var t in typed)
            {
                typedTable.Put(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = t.Id,
                    ["enabled"] = t.Enabled,
                    ["seen_at"] = t.SeenAt,
                    ["meta"] = new PgText("{}"),
                    ["scores"] = new PgText("{}"),
                });
            }

            var electric = new SubsetElectric(new Dictionary<string, Table>(StringComparer.Ordinal)
            {
                ["runners"] = runnerTable,
                ["sessions"] = sessionTable,
                ["typed"] = typedTable,
            });
            electric.Fake = await FakeElectric.StartAsync(electric.HandleAsync);
            return electric;
        }

        public static Dictionary<string, object?> Runner(FakeRunnerRow r) => new(StringComparer.Ordinal)
        {
            ["id"] = r.Id,
            ["label"] = r.Label,
            ["status"] = r.Status,
            ["active_count"] = r.ActiveCount,
        };

        public static Dictionary<string, object?> Session(FakeSessionRow s) => new(StringComparer.Ordinal)
        {
            ["id"] = s.Id,
            ["runner_id"] = s.RunnerId,
            ["title"] = s.Title,
        };

        private async Task HandleAsync(HttpContext ctx, int index)
        {
            var table = _tables[ctx.Request.Query["table"].ToString()];
            var subset = await ReadSubsetAsync(ctx);
            if (subset is not null)
            {
                await ServeSnapshotAsync(ctx, table, subset);
                return;
            }

            if (ctx.Request.Query["offset"] == "-1" && Interlocked.Decrement(ref RefuseHistory) >= 0)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            await table.ServeLogAsync(ctx, fullSnapshot: ctx.Request.Query["log"] != "changes_only", () => HoldLive);
        }

        /// <summary>Subset fields from a GET query (<c>subset__*</c>) or a POST body, or null for a plain shape request.</summary>
        private static async Task<JsonObject?> ReadSubsetAsync(HttpContext ctx)
        {
            if (HttpMethods.IsPost(ctx.Request.Method))
            {
                return JsonNode.Parse(await new StreamReader(ctx.Request.Body).ReadToEndAsync()) as JsonObject;
            }

            JsonObject? subset = null;
            foreach (var (key, value) in ctx.Request.Query)
            {
                if (key.StartsWith("subset__", StringComparison.Ordinal))
                {
                    var field = key["subset__".Length..];
                    subset ??= [];
                    subset[field] = field is "where_expr" or "order_by_expr" or "params"
                        ? JsonNode.Parse(value.ToString())
                        : JsonValue.Create(value.ToString());
                }
            }

            return subset;
        }

        private async Task ServeSnapshotAsync(HttpContext ctx, Table table, JsonObject subset)
        {
            var parameters = ReadParams(subset["params"]);
            var where = subset["where_expr"];
            if (where is null && subset["where"] is not null)
            {
                throw new InvalidOperationException("Expected where_expr alongside the SQL where.");
            }

            var order = subset["order_by_expr"] as JsonArray ?? [];
            var limit = ReadInt(subset["limit"]);
            var offset = ReadInt(subset["offset"]);
            _requests.Enqueue(new SubsetRequest(
                table.Name,
                limit,
                offset,
                string.Join(", ", order.Select(o => o!.ToJsonString())),
                where?.ToJsonString() ?? "-"));

            IEnumerable<Dictionary<string, object?>> rows = table.Snapshot()
                .Where(row => where is null || Truthy(Evaluate(where, row, table, parameters)));
            if (order.Count > 0)
            {
                rows = rows.Order(Comparer<Dictionary<string, object?>>.Create((a, b) => CompareRows(a, b, order)));
            }

            if (offset is { } skip)
            {
                rows = rows.Skip(skip);
            }

            if (limit is { } take)
            {
                rows = rows.Take(take);
            }

            var data = string.Join(',', rows.ToList().Select(table.InsertJson));
            var mark = Interlocked.Increment(ref _snapshotMark);
            OnSnapshotServed?.Invoke(mark - 1);
            ctx.Response.Headers["electric-handle"] = table.Handle;
            ctx.Response.Headers["electric-schema"] = table.Schema;

            // Like Electric, report the log's current end, which can be past changes this subset doesn't include.
            ctx.Response.Headers["electric-offset"] = table.LogEnd;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(
                $$$"""{"metadata":{"snapshot_mark":{{{mark}}},"database_lsn":"1","xmin":"{{{VisibleBelow}}}","xmax":"{{{VisibleBelow}}}","xip_list":[]},"data":[{{{data}}}]}""");
        }

        private static int? ReadInt(JsonNode? node) => node switch
        {
            null => null,
            JsonValue v when v.TryGetValue<int>(out var i) => i,
            JsonValue v => int.Parse(v.ToString(), CultureInfo.InvariantCulture),
            _ => null,
        };

        private static Dictionary<int, string?> ReadParams(JsonNode? node)
        {
            var result = new Dictionary<int, string?>();
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (k, v) in obj)
                    {
                        result[int.Parse(k, CultureInfo.InvariantCulture)] = v?.ToString();
                    }

                    break;
                case JsonArray arr:
                    for (var i = 0; i < arr.Count; i++)
                    {
                        result[i + 1] = arr[i]?.ToString();
                    }

                    break;
            }

            return result;
        }

        private static bool Truthy(object? value) => value is true;

        /// <summary>Evaluates a where_expr node with SQL three-valued logic (null = unknown).</summary>
        private static object? Evaluate(JsonNode node, Dictionary<string, object?> row, Table table, Dictionary<int, string?> parameters)
        {
            var type = node["type"]!.GetValue<string>();
            if (type == "ref")
            {
                return row.GetValueOrDefault(node["column"]!.GetValue<string>());
            }

            if (type == "val")
            {
                return parameters[node["paramIndex"]!.GetValue<int>()];
            }

            var name = node["name"]!.GetValue<string>();
            var args = node["args"]!.AsArray();
            object? Arg(int i) => Evaluate(args[i]!, row, table, parameters);

            switch (name)
            {
                case "and":
                {
                    var anyUnknown = false;
                    foreach (var a in args)
                    {
                        var v = Evaluate(a!, row, table, parameters);
                        if (v is false)
                        {
                            return false;
                        }

                        anyUnknown |= v is null;
                    }

                    return anyUnknown ? null : true;
                }

                case "or":
                {
                    var anyUnknown = false;
                    foreach (var a in args)
                    {
                        var v = Evaluate(a!, row, table, parameters);
                        if (v is true)
                        {
                            return true;
                        }

                        anyUnknown |= v is null;
                    }

                    return anyUnknown ? null : false;
                }

                case "not":
                    return Arg(0) switch { true => false, false => true, _ => null };
                case "isNull":
                    return Arg(0) is null;
                case "in":
                {
                    var column = Arg(0);
                    if (column is null)
                    {
                        return null;
                    }

                    var literal = (string)Arg(1)!;
                    var elements = literal.Trim('{', '}').Split(',').Select(e => e.Trim('"'));
                    return elements.Any(e => CompareTyped(column, e) == 0);
                }

                case "eq" or "gt" or "gte" or "lt" or "lte":
                {
                    var left = Arg(0);
                    var right = Arg(1);
                    if (left is null || right is null)
                    {
                        return null;
                    }

                    // Parameters arrive as text; compare them as the column's type, whichever side they are on.
                    var leftIsParam = args[0]!["type"]!.GetValue<string>() == "val";
                    var rightIsParam = args[1]!["type"]!.GetValue<string>() == "val";
                    var c = rightIsParam ? CompareTyped(left, (string)right)
                        : leftIsParam ? -CompareTyped(right, (string)left)
                        : ((IComparable)left).CompareTo(right);
                    return name switch
                    {
                        "eq" => c == 0,
                        "gt" => c > 0,
                        "gte" => c >= 0,
                        "lt" => c < 0,
                        _ => c <= 0,
                    };
                }

                default:
                    throw new NotSupportedException($"Fake Electric can't evaluate '{name}'.");
            }
        }

        /// <summary>Compares a typed column value to a parameter's text, as Postgres does after casting the parameter.</summary>
        private static int CompareTyped(object column, string parameter) => column switch
        {
            Guid g => g.CompareTo(Guid.Parse(parameter)),
            int i => i.CompareTo(int.Parse(parameter, CultureInfo.InvariantCulture)),
            long l => l.CompareTo(long.Parse(parameter, CultureInfo.InvariantCulture)),
            bool b => b.CompareTo(bool.Parse(parameter)),
            DateTimeOffset t => t.CompareTo(DateTimeOffset.Parse(parameter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)),
            string s => string.CompareOrdinal(s, parameter),
            _ => throw new NotSupportedException(column.GetType().Name),
        };

        private static int CompareRows(Dictionary<string, object?> a, Dictionary<string, object?> b, JsonArray order)
        {
            foreach (var clause in order)
            {
                var column = clause!["column"]!.GetValue<string>();
                var descending = clause["direction"]?.GetValue<string>() == "desc";
                var nullsFirst = clause["nulls"]?.GetValue<string>() is { } nulls ? nulls == "first" : descending;
                var x = a.GetValueOrDefault(column);
                var y = b.GetValueOrDefault(column);
                int c;
                if (x is null || y is null)
                {
                    c = x is null && y is null ? 0 : (x is null) == nullsFirst ? -1 : 1;
                }
                else
                {
                    c = ((IComparable)x).CompareTo(y);
                    if (descending)
                    {
                        c = -c;
                    }
                }

                if (c != 0)
                {
                    return c;
                }
            }

            return 0;
        }

        public async ValueTask DisposeAsync() => await Fake.DisposeAsync();

        /// <summary>One table's rows and its live log.</summary>
        internal sealed class Table(string name, string schema, string handle)
        {
            private readonly Lock _gate = new();
            private readonly Dictionary<object, Dictionary<string, object?>> _rows = [];
            private readonly List<string> _log = [];
            private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public string Name { get; } = name;

            public string Schema { get; } = schema;

            public string Handle { get; } = handle;

            public string LogEnd
            {
                get
                {
                    lock (_gate)
                    {
                        return $"0_{_log.Count}";
                    }
                }
            }

            public List<Dictionary<string, object?>> Snapshot()
            {
                lock (_gate)
                {
                    return [.. _rows.Values.Select(r => new Dictionary<string, object?>(r, StringComparer.Ordinal))];
                }
            }

            public void Put(Dictionary<string, object?> row)
            {
                lock (_gate)
                {
                    _rows[row["id"]!] = row;
                }
            }

            /// <summary>Changes a row and appends the matching live message (insert, full-row update, or delete).</summary>
            public void Change(object id, Dictionary<string, object?>? row)
            {
                TaskCompletionSource signal;
                lock (_gate)
                {
                    var existed = _rows.ContainsKey(id);
                    if (row is null)
                    {
                        _rows.Remove(id);
                        _log.Add($$$"""{"key":"{{{Key(id)}}}","headers":{"operation":"delete"},"value":{"id":"{{{id}}}"}}""");
                    }
                    else
                    {
                        _rows[id] = row;
                        _log.Add(Message(row, existed ? "update" : "insert"));
                    }

                    signal = _changed;
                    _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                signal.TrySetResult();
            }

            /// <summary>Changes some columns, sending only those and the key as Electric does by default.</summary>
            public void Patch(object id, ulong txid, params (string Column, object? Value)[] columns)
            {
                TaskCompletionSource signal;
                lock (_gate)
                {
                    var value = new JsonObject { ["id"] = PostgresText(id) };
                    var row = new Dictionary<string, object?>(_rows[id], StringComparer.Ordinal);
                    foreach (var (column, v) in columns)
                    {
                        row[column] = v;
                        value[column] = PostgresText(v);
                    }

                    _rows[id] = row;
                    _log.Add($$$"""{"key":"{{{Key(id)}}}","headers":{"operation":"update","txids":[{{{txid}}}],"lsn":"0","op_position":{{{_log.Count + 1}}}},"value":{{{value.ToJsonString()}}}}""");
                    signal = _changed;
                    _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                signal.TrySetResult();
            }

            public string InsertJson(Dictionary<string, object?> row) => Message(row, "insert");

            /// <summary>Electric's key format, escaped for JSON.</summary>
            private string Key(object id) => "\\\"public\\\".\\\"" + Name + "\\\"/\\\"" + id + "\\\"";

            private string Message(Dictionary<string, object?> row, string operation)
            {
                var value = new JsonObject();
                foreach (var (column, v) in row)
                {
                    value[column] = PostgresText(v);
                }

                return $$$"""{"key":"{{{Key(row["id"]!)}}}","headers":{"operation":"{{{operation}}}"},"value":{{{value.ToJsonString()}}}}""";
            }

            /// <summary>A value as Postgres (and so Electric) prints it.</summary>
            private static string? PostgresText(object? v) => v switch
            {
                null => null,
                PgText raw => raw.Text,
                bool b => b ? "t" : "f",
                DateTimeOffset t => t.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00",
                _ => Convert.ToString(v, CultureInfo.InvariantCulture),
            };

            /// <summary>Serves the shape log: the initial request gets the rows (full shapes) or nothing (changes_only).</summary>
            public async Task ServeLogAsync(HttpContext ctx, bool fullSnapshot, Func<Task> holdLive)
            {
                var reqOffset = ctx.Request.Query["offset"].ToString();
                if (reqOffset is "-1" or "now")
                {
                    string body;
                    int cur;
                    lock (_gate)
                    {
                        cur = _log.Count;
                        var rows = fullSnapshot ? _rows.Values.Select(InsertJson) : reqOffset == "-1" ? _log : [];
                        body = $"[{string.Join(',', rows.Append(FakeElectric.UpToDate))}]";
                    }

                    await FakeElectric.WriteJsonAsync(ctx, body, handle: Handle, offset: $"0_{cur}", cursor: $"0_{cur}", schema: Schema);
                    return;
                }

                var clientIndex = reqOffset.StartsWith("0_", StringComparison.Ordinal) && int.TryParse(reqOffset.AsSpan(2), out var parsed) ? parsed : 0;
                while (true)
                {
                    string? body = null;
                    int next;
                    Task wait;
                    lock (_gate)
                    {
                        next = _log.Count;
                        if (clientIndex < _log.Count)
                        {
                            body = $"[{string.Join(',', _log.Skip(clientIndex).Append(FakeElectric.UpToDate))}]";
                            wait = Task.CompletedTask;
                        }
                        else
                        {
                            wait = _changed.Task;
                        }
                    }

                    if (body is not null)
                    {
                        try
                        {
                            await holdLive().WaitAsync(ctx.RequestAborted);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        await FakeElectric.WriteJsonAsync(ctx, body, handle: Handle, offset: $"0_{next}", cursor: $"0_{next}", schema: Schema);
                        return;
                    }

                    try
                    {
                        await wait.WaitAsync(ctx.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
    }
}
