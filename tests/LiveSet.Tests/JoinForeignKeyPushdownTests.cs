using DynamicData;
using DynamicData.Kernel;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class JoinForeignKeyPushdownTests
{
    private sealed record User(string Id, string Name);

    private sealed record Org(int Id, string Name);

    private sealed record ProjectRow(int Id, string Name, int OrgId);

    private sealed record TaskRow(int Id, string Title, int ProjectId, string? AssigneeId, int? BadgeId = null);

    private readonly record struct Badge(int Id, string Label);

    private sealed record ComputedKeyUser(string First, string Last, string DisplayName)
    {
        public string CompositeKey => $"{First}:{Last}";
    }

    [Fact]
    public void LeftJoin_OnDemandParent_BatchesDistinctNonNullForeignKeysIntoSingleSortedInSubset_AndEvictsOnDispose()
    {
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var usersSource = new InMemoryLiveSource<User, string>(u => u.Id);

        tasksSource.Default.Reset([
            new TaskRow(1, "first", ProjectId: 1, AssigneeId: "u2"),
            new TaskRow(2, "unassigned", ProjectId: 1, AssigneeId: null),
            new TaskRow(3, "second", ProjectId: 1, AssigneeId: "u1"),
            new TaskRow(4, "duplicate-fk", ProjectId: 1, AssigneeId: "u2"),
            new TaskRow(5, "other-project", ProjectId: 2, AssigneeId: "u99"),
        ]);

        var allUsers = Enumerable.Range(1, 200)
            .Select(i => new User($"u{i}", $"User {i}"))
            .ToArray();
        usersSource.Default.Reset(allUsers);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<User, string>(u => u.Id, u => u.InMemory(usersSource).OnDemand());

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var users = scope.ServiceProvider.GetRequiredService<ILiveTable<User, string>>();

        using var rawUsersCache = users.Connect().AsObservableCache();
        Assert.Empty(rawUsersCache.Items);

        var joinStream = tasks
            .Where(t => t.ProjectId == 1)
            .LeftJoin(users, t => t.AssigneeId, (task, user) => (Task: task, UserName: user?.Name));

        var changeSets = new List<IChangeSet<(TaskRow Task, string? UserName), int>>();
        using var sub = joinStream.Changes.Subscribe(changeSets.Add);

        // Synchronous subset loader resolves in one atomic ChangeSet without intermediate null-parent double emission!
        var initialBatch = Assert.Single(changeSets);
        Assert.Equal(4, initialBatch.Count);
        Assert.All(initialBatch, c => Assert.Equal(ChangeReason.Add, c.Reason));

        var byTaskId = initialBatch.ToDictionary(c => c.Key, c => c.Current.UserName);
        Assert.Equal("User 2", byTaskId[1]);
        Assert.Null(byTaskId[2]);
        Assert.Equal("User 1", byTaskId[3]);
        Assert.Equal("User 2", byTaskId[4]);

        // Only 1 batched sorted IN ('u1', 'u2') subset was requested on users — never LiveSubset.All!
        Assert.Equal(1, usersSource.Default.SubsetLoadCount);
        var activeUserSubset = Assert.Single(usersSource.Default.ActiveSubsets);
        Assert.Equal(new LiveSubset(where: LiveWhereNode.In(nameof(User.Id), ["u1", "u2"])), activeUserSubset);
        Assert.Equal(["u1", "u2"], rawUsersCache.Keys.Order());
        Assert.All(joinStream.Sources, s => Assert.True(s.IsSynced));

        // Disposing the join subscription releases the FK subset lease and evicts u1 & u2 from the OnDemand parent table.
        sub.Dispose();
        Assert.Empty(usersSource.Default.ActiveSubsets);
        Assert.Empty(rawUsersCache.Items);
    }

    [Fact]
    public void InnerJoin_And_LeftJoinOptional_ValueTypeParent_OnDemand_PushDownForeignKeys_AndTrackCombinedIsSynced()
    {
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var badgesSource = new InMemoryLiveSource<Badge, int>(b => b.Id);

        tasksSource.Default.Reset([
            new TaskRow(1, "badged-a", ProjectId: 1, AssigneeId: null, BadgeId: 20),
            new TaskRow(2, "no-badge", ProjectId: 1, AssigneeId: null, BadgeId: null),
            new TaskRow(3, "badged-b", ProjectId: 1, AssigneeId: null, BadgeId: 10),
            new TaskRow(4, "empty-fk-project", ProjectId: 2, AssigneeId: null, BadgeId: null),
        ]);
        badgesSource.Default.Reset([
            new Badge(10, "Gold"),
            new Badge(20, "Silver"),
            new Badge(30, "Bronze"),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<Badge, int>(b => b.Id, b => b.InMemory(badgesSource).OnDemand());

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var badges = scope.ServiceProvider.GetRequiredService<ILiveTable<Badge, int>>();

        tasksSource.Default.DeferSubsetLoads = true;
        badgesSource.Default.DeferSubsetLoads = true;

        var innerStream = tasks
            .Where(t => t.ProjectId == 1)
            .InnerJoin(badges, t => t.BadgeId, (task, badge) => (task.Id, badge.Label));
        var optionalStream = tasks
            .Where(t => t.ProjectId == 1)
            .LeftJoinOptional(badges, t => t.BadgeId, (task, badge) => (task.Id, Label: badge.HasValue ? badge.Value.Label : "none"));

        using var innerCache = innerStream.AsObservableCache();
        using var optionalCache = optionalStream.AsObservableCache();

        Assert.False(innerStream.Sources.All(s => s.IsSynced));
        Assert.False(optionalStream.Sources.All(s => s.IsSynced));
        Assert.Empty(badgesSource.Default.ActiveSubsets);

        // Complete child subset load: left rows arrive, triggering batched IN (10, 20) on badges; combined IsSynced stays false!
        tasksSource.Default.CompleteDeferredSubsets();
        Assert.False(innerStream.Sources.All(s => s.IsSynced));
        Assert.False(optionalStream.Sources.All(s => s.IsSynced));
        Assert.Empty(innerCache.Items);
        Assert.Equal(3, optionalCache.Count);
        Assert.All(optionalCache.Items, item => Assert.Equal("none", item.Label));

        var badgeSubset = Assert.Single(badgesSource.Default.ActiveSubsets);
        Assert.Equal(new LiveSubset(where: LiveWhereNode.In(nameof(Badge.Id), [10, 20])), badgeSubset);
        Assert.Equal(1, badgesSource.Default.SubsetLoadCount); // Shared across both joins!

        // Now complete parent badge subset load -> both joins populate and combined IsSynced flips true!
        badgesSource.Default.CompleteDeferredSubsets();
        Assert.True(innerStream.Sources.All(s => s.IsSynced));
        Assert.True(optionalStream.Sources.All(s => s.IsSynced));
        Assert.Equal([(1, "Silver"), (3, "Gold")], innerCache.Items.OrderBy(x => x.Id));
        Assert.Equal([(1, "Silver"), (2, "none"), (3, "Gold")], optionalCache.Items.OrderBy(x => x.Id));

        // A child query whose rows all have null FKs flips combined IsSynced = true with ZERO parent subset loads!
        var badgeLoadsBefore = badgesSource.Default.SubsetLoadCount;
        var allNullFkStream = tasks
            .Where(t => t.ProjectId == 2)
            .LeftJoinOptional(badges, t => t.BadgeId, (task, badge) => (task.Id, HasBadge: badge.HasValue));
        using var allNullFkCache = allNullFkStream.AsObservableCache();
        Assert.False(allNullFkStream.Sources.All(s => s.IsSynced));

        tasksSource.Default.CompleteDeferredSubsets();
        Assert.True(allNullFkStream.Sources.All(s => s.IsSynced));
        Assert.Equal([(4, false)], allNullFkCache.Items);
        Assert.Equal(badgeLoadsBefore, badgesSource.Default.SubsetLoadCount);
    }

    [Fact]
    public void ChainedMultiHopOnDemandJoins_PushDownCascadingBatchedInSubsets()
    {
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<ProjectRow, int>(p => p.Id);
        var orgsSource = new InMemoryLiveSource<Org, int>(o => o.Id);

        tasksSource.Default.Reset([
            new TaskRow(1, "t1", ProjectId: 20, AssigneeId: "u1"),
            new TaskRow(2, "t2", ProjectId: 10, AssigneeId: "u1"),
        ]);
        projectsSource.Default.Reset([
            new ProjectRow(10, "Alpha", OrgId: 200),
            new ProjectRow(20, "Beta", OrgId: 100),
            new ProjectRow(30, "Unused", OrgId: 300),
        ]);
        orgsSource.Default.Reset([
            new Org(100, "Acme"),
            new Org(200, "Globex"),
            new Org(300, "UnusedOrg"),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<ProjectRow, int>(p => p.Id, p => p.InMemory(projectsSource).OnDemand())
            .AddTable<Org, int>(o => o.Id, o => o.InMemory(orgsSource).OnDemand());

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<ProjectRow, int>>();
        var orgs = scope.ServiceProvider.GetRequiredService<ILiveTable<Org, int>>();

        var joined = tasks
            .Where(t => t.AssigneeId == "u1")
            .LeftJoin(projects, t => t.ProjectId, (task, proj) => (Task: task, Project: proj))
            .LeftJoin(orgs, pair => pair.Project?.OrgId, (pair, org) => (pair.Task.Id, Project: pair.Project?.Name, Org: org?.Name));

        using var cache = joined.AsObservableCache();
        Assert.True(joined.Sources.All(s => s.IsSynced));
        Assert.Equal([(1, "Beta", "Acme"), (2, "Alpha", "Globex")], cache.Items.OrderBy(x => x.Id));

        Assert.Equal([new LiveSubset(where: LiveWhereNode.In(nameof(ProjectRow.Id), [10, 20]))], projectsSource.Default.ActiveSubsets);
        Assert.Equal([new LiveSubset(where: LiveWhereNode.In(nameof(Org.Id), [100, 200]))], orgsSource.Default.ActiveSubsets);
    }

    [Fact]
    public void ReactivePagination_StaleWhileRevalidate_RetainsOverlappingParentRowWithoutFlicker_AndEvictsRetiredParents()
    {
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var usersSource = new InMemoryLiveSource<User, string>(u => u.Id);

        tasksSource.Default.Reset([
            new TaskRow(1, "p1-a", ProjectId: 1, AssigneeId: "u1"),
            new TaskRow(2, "p1-b", ProjectId: 1, AssigneeId: "u2"),
            new TaskRow(3, "p2-a", ProjectId: 2, AssigneeId: "u2"),
            new TaskRow(4, "p2-b", ProjectId: 2, AssigneeId: "u3"),
        ]);
        usersSource.Default.Reset([
            new User("u1", "Alice"),
            new User("u2", "Bob"),
            new User("u3", "Carol"),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<User, string>(u => u.Id, u => u.InMemory(usersSource).OnDemand());

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var users = scope.ServiceProvider.GetRequiredService<ILiveTable<User, string>>();
        using var rawUsers = users.Connect().AsObservableCache();
        using var projectVar = new ReactiveVar<int>(1);

        var stream = tasks
            .Where(t => t.ProjectId == projectVar.Value)
            .LeftJoin(users, t => t.AssigneeId, (task, user) => (task.Id, UserName: user?.Name));

        var observedTask3Names = new List<string?>();
        using var cache = stream.AsObservableCache();
        using var observeTask3 = cache.Connect().Subscribe(_ =>
        {
            var look = cache.Lookup(3);
            if (look.HasValue)
            {
                observedTask3Names.Add(look.Value.UserName);
            }
        });

        Assert.Equal([(1, "Alice"), (2, "Bob")], cache.Items.OrderBy(x => x.Id));
        Assert.Equal(["u1", "u2"], rawUsers.Keys.Order());

        // Defer ONLY users loads so tasks switches immediately to project 2 (referencing u2 & u3) while users IN ('u2', 'u3') is in flight!
        usersSource.Default.DeferSubsetLoads = true;
        projectVar.Value = 2;

        // Overlapping parent "u2" ("Bob") stayed retained in `users` without flickering to null while "u3" loads!
        Assert.Equal(["u1", "u2"], rawUsers.Keys.Order());
        Assert.Equal([(3, "Bob"), (4, (string?)null)], cache.Items.OrderBy(x => x.Id));
        Assert.DoesNotContain(null, observedTask3Names);

        // Complete deferred users subset load -> "u3" arrives AND "u1" is evicted!
        usersSource.Default.CompleteDeferredSubsets();
        Assert.Equal([(3, "Bob"), (4, "Carol")], cache.Items.OrderBy(x => x.Id));
        Assert.Equal(["u2", "u3"], rawUsers.Keys.Order());
        Assert.True(SpinWait.SpinUntil(() => usersSource.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));
        Assert.Single(usersSource.Default.ActiveSubsets);
    }

    [Fact]
    public void InitialLoading_FkSetChange_BothReentrantlyDuringFirstSnapshotAndBeforeFirstSnapshot_RetainsOverlappingParentsWithoutEviction()
    {
        // Part 1: Re-entrant FK-set switch inside a parent Connect() subscriber when the first IN ('u1', 'u2') snapshot
        // applies rows (before lease.NotifySnapshot() transitions InitialLoading -> Active).
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var usersSource = new InMemoryLiveSource<User, string>(u => u.Id);

        tasksSource.Default.Reset([
            new TaskRow(1, "p1-a", ProjectId: 1, AssigneeId: "u1"),
            new TaskRow(2, "p1-b", ProjectId: 1, AssigneeId: "u2"),
            new TaskRow(3, "p2-a", ProjectId: 2, AssigneeId: "u2"),
            new TaskRow(4, "p2-b", ProjectId: 2, AssigneeId: "u3"),
        ]);
        usersSource.Default.Reset([
            new User("u1", "Alice"),
            new User("u2", "Bob"),
            new User("u3", "Carol"),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<User, string>(u => u.Id, u => u.InMemory(usersSource).OnDemand());

        using var root = services.BuildServiceProvider();
        using var scope1 = root.CreateScope();
        var tasks1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var users1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<User, string>>();
        using var rawUsers1 = users1.Connect().AsObservableCache();
        using var projectVar1 = new ReactiveVar<int>(1);

        usersSource.Default.DeferSubsetLoads = true;

        var stream1 = tasks1
            .Where(t => t.ProjectId == projectVar1.Value)
            .LeftJoin(users1, t => t.AssigneeId, (task, user) => (task.Id, UserName: user?.Name));
        using var cache1 = stream1.AsObservableCache();

        var switchedReentrantly = false;
        using var reentrantTrigger = users1.Connect().Subscribe(_ =>
        {
            if (!switchedReentrantly && rawUsers1.Lookup("u2").HasValue)
            {
                switchedReentrantly = true;
                projectVar1.Value = 2;
            }
        });

        var firstSubset = new LiveSubset(where: LiveWhereNode.In(nameof(User.Id), ["u1", "u2"]));
        Assert.True(usersSource.Default.TryCompleteSubset(firstSubset));
        Assert.True(switchedReentrantly);

        // Overlapping parent "u2" ("Bob") must remain retained in users1 and matched on task 3 while IN ('u2', 'u3') is still deferred!
        Assert.True(rawUsers1.Lookup("u2").HasValue);
        Assert.Equal([(3, "Bob"), (4, (string?)null)], cache1.Items.OrderBy(x => x.Id));

        // Completing IN ('u2', 'u3') resolves task 4 ("Carol") and evicts "u1":
        usersSource.Default.CompleteDeferredSubsets();
        Assert.Equal([(3, "Bob"), (4, "Carol")], cache1.Items.OrderBy(x => x.Id));
        Assert.Equal(["u2", "u3"], rawUsers1.Keys.Order());
        Assert.True(SpinWait.SpinUntil(() => usersSource.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));

        // Part 2: FK-set switch in scope2 BEFORE the first parent subset has delivered any snapshot yet:
        using var scope2 = root.CreateScope();
        var tasks2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var users2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<User, string>>();
        using var rawUsers2 = users2.Connect().AsObservableCache();
        using var projectVar2 = new ReactiveVar<int>(1);

        usersSource.Default.Reset([
            new User("u1", "Alice"),
            new User("u2", "Bob"),
            new User("u3", "Carol"),
        ]);
        // Clear scope1's subscription first so scope2 starts fresh deferred loads:
        cache1.Dispose();
        reentrantTrigger.Dispose();
        Assert.True(SpinWait.SpinUntil(() => usersSource.Default.ActiveSubsets.Count == 0, TimeSpan.FromSeconds(30)));

        var stream2 = tasks2
            .Where(t => t.ProjectId == projectVar2.Value)
            .LeftJoin(users2, t => t.AssigneeId, (task, user) => (task.Id, UserName: user?.Name));
        using var cache2 = stream2.AsObservableCache();
        Assert.False(stream2.Sources.All(s => s.IsSynced));

        // Switch project 1 -> 2 while IN ('u1', 'u2') is still in flight; IN ('u1', 'u2') stays retained until IN ('u2', 'u3') lands!
        projectVar2.Value = 2;
        Assert.Equal(2, usersSource.Default.ActiveSubsets.Count);

        // If the earlier IN ('u1', 'u2') response arrives first, "u2" ("Bob") immediately populates task 3 while IsSynced waits for IN ('u2', 'u3'):
        Assert.True(usersSource.Default.TryCompleteSubset(firstSubset));
        Assert.Equal([(3, "Bob"), (4, (string?)null)], cache2.Items.OrderBy(x => x.Id));
        Assert.False(stream2.Sources.All(s => s.IsSynced));

        // Now IN ('u2', 'u3') arrives -> task 4 resolves, IsSynced flips true, and IN ('u1', 'u2') is released!
        usersSource.Default.CompleteDeferredSubsets();
        Assert.True(stream2.Sources.All(s => s.IsSynced));
        Assert.Equal([(3, "Bob"), (4, "Carol")], cache2.Items.OrderBy(x => x.Id));
        Assert.Equal(["u2", "u3"], rawUsers2.Keys.Order());
        Assert.True(SpinWait.SpinUntil(() => usersSource.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void CrossQueryDeduplication_DifferentArrivalOrders_CollapseToSingleSharedInSubset()
    {
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var usersSource = new InMemoryLiveSource<User, string>(u => u.Id);

        tasksSource.Default.Reset([
            new TaskRow(1, "s1-first", ProjectId: 1, AssigneeId: "u2"),
            new TaskRow(2, "s1-second", ProjectId: 1, AssigneeId: "u1"),
            new TaskRow(3, "s2-first", ProjectId: 2, AssigneeId: "u1"),
            new TaskRow(4, "s2-second", ProjectId: 2, AssigneeId: "u2"),
        ]);
        usersSource.Default.Reset([new User("u1", "Alice"), new User("u2", "Bob")]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<User, string>(u => u.Id, u => u.InMemory(usersSource).OnDemand());

        using var root = services.BuildServiceProvider();
        using var scope1 = root.CreateScope();
        using var scope2 = root.CreateScope();

        var tasks1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var users1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<User, string>>();
        var tasks2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var users2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<User, string>>();

        using var join1 = tasks1.Where(t => t.ProjectId == 1).LeftJoin(users1, t => t.AssigneeId, (t, u) => (t.Id, u?.Name)).AsObservableCache();
        using var join2 = tasks2.Where(t => t.ProjectId == 2).InnerJoin(users2, t => t.AssigneeId, (t, u) => (t.Id, u.Name)).AsObservableCache();
        var sortedIds = new[] { "u1", "u2" };
        using var directIn = users1.Where(u => sortedIds.Contains(u.Id)).AsObservableCache();

        Assert.Equal(1, usersSource.Default.SubsetLoadCount);
        Assert.Single(usersSource.Default.ActiveSubsets);
    }

    [Fact]
    public void UnmappedComputedPrimaryKey_StrictModeThrows_NonStrictReportsOnUntranslatedAndFallsBack()
    {
        var tasksSource = new InMemoryLiveSource<TaskRow, int>(t => t.Id);
        var usersSource = new InMemoryLiveSource<ComputedKeyUser, string>(u => u.CompositeKey);
        tasksSource.Default.Reset([new TaskRow(1, "t1", ProjectId: 1, AssigneeId: "Ada:Lovelace")]);
        usersSource.Default.Reset([new ComputedKeyUser("Ada", "Lovelace", "Ada Lovelace")]);

        // 1. Strict = true throws LiveSubsetTranslationException synchronously on join construction:
        var strictServices = new ServiceCollection();
        strictServices.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<ComputedKeyUser, string>(u => u.CompositeKey, u => u.InMemory(usersSource).OnDemand(o => o.Strict = true));

        using var strictRoot = strictServices.BuildServiceProvider();
        using var strictScope = strictRoot.CreateScope();
        var strictTasks = strictScope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var strictUsers = strictScope.ServiceProvider.GetRequiredService<ILiveTable<ComputedKeyUser, string>>();

        Assert.Throws<LiveSubsetTranslationException>(() =>
            strictTasks.Where(t => t.ProjectId == 1).LeftJoin(strictUsers, t => t.AssigneeId, (t, u) => (t.Id, u?.DisplayName)));

        // 2. Non-strict reports OnUntranslated and falls back cleanly:
        var reported = new List<LiveUntranslatedFragment>();
        var fallbackServices = new ServiceCollection();
        fallbackServices.AddLiveSet()
            .AddTable<TaskRow, int>(t => t.Id, t => t.InMemory(tasksSource).OnDemand())
            .AddTable<ComputedKeyUser, string>(
                u => u.CompositeKey,
                u => u.InMemory(usersSource).OnDemand(o => o.OnUntranslated = reported.Add));

        using var fallbackRoot = fallbackServices.BuildServiceProvider();
        using var fallbackScope = fallbackRoot.CreateScope();
        var fallbackTasks = fallbackScope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();
        var fallbackUsers = fallbackScope.ServiceProvider.GetRequiredService<ILiveTable<ComputedKeyUser, string>>();

        using var cache = fallbackTasks
            .Where(t => t.ProjectId == 1)
            .LeftJoin(fallbackUsers, t => t.AssigneeId, (t, u) => (t.Id, u?.DisplayName))
            .AsObservableCache();

        Assert.Single(reported);
        Assert.Equal([(1, "Ada Lovelace")], cache.Items);
    }
}
