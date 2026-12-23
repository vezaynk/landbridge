using System.Diagnostics;
using DynamicData;
using DynamicData.Binding;
using Xunit.Abstractions;

namespace LiveSet.Tests;

/// <summary>
/// Oracle fuzz suite (spec §12.3): random interleavings of upstream changes, resets, query parameter changes, identity
/// switches and optimistic mutations (stacked, resolved out of order, failing, timing out), checked after every step
/// against a naive model that recomputes the §6.3 overlay and the query with LINQ from scratch.
/// </summary>
public sealed class OracleFuzzTests(ITestOutputHelper output)
{
    private const int SeedCount = 500;
    private const int Steps = 200;
    private const int MaxKey = 8;
    private static readonly TimeSpan FenceTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] SourceKeys = ["a", "b", "c"];
    private static readonly string[] Titles = ["alpha", "beta", "gamma", "delta"];

    private static readonly (string Name, Func<Todo, Todo> Change)[] Changes =
    [
        ("Value+1", t => t with { Value = t.Value + 1 }),
        ("Value+1&DerivedTitle", t => t with { Value = t.Value + 1, Title = $"n{t.Value + 1}" }),
        ("Title+!", t => t with { Title = t.Title + "!" }),
        ("Done!", t => t with { Done = !t.Done }),
        ("Project+1", t => t with { ProjectId = (t.ProjectId + 1) % 4 }),
        ("Secret!", t => t with { Secret = !t.Secret }),
    ];

    private enum Kind
    {
        Insert,
        Update,
        Delete,
    }

    private enum Plan
    {
        Succeed,
        Throw,
        Gate,
        Fence,
    }

    [Fact]
    public async Task Fuzz_MatchesOracle()
    {
        var stopwatch = Stopwatch.StartNew();
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            await RunSeed(seed);
        }

        output.WriteLine($"{SeedCount} seeds x {Steps} steps in {stopwatch.Elapsed.TotalSeconds:F1} s");
        output.WriteLine(string.Join(", ", Stats.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}")));
        Assert.All(["completed", "failed", "timeout", "identity-failed", "rejected", "stacked", "mirror-two-step"], k => Assert.True(Stats.GetValueOrDefault(k) > 0, k));
    }

    private static readonly Dictionary<string, int> Stats = [];

    private static void Count(string what) => Stats[what] = Stats.GetValueOrDefault(what) + 1;

    [Theory]
    [InlineData(4242)]
    public Task Fuzz_Replay(int seed) => RunSeed(seed);

    private static async Task RunSeed(int seed)
    {
        var run = new Run(seed);
        try
        {
            await run.Execute();
        }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException(
                $"Fuzz seed {seed} failed at step {run.Step} (replay with Fuzz_Replay({seed})).\nRecent ops:\n  {string.Join("\n  ", run.Log.TakeLast(20))}\n{ex}");
        }
    }

    private sealed record View(int Id, string Title, int Value, bool Done, string? Project);

    private sealed class ModelTx
    {
        public required long Order { get; init; }

        public required int Key { get; init; }

        public required Kind Kind { get; init; }

        public Todo? Row { get; init; }

        public Func<Todo, Todo>? Change { get; init; }

        public required Plan Plan { get; init; }

        public TaskCompletionSource? Gate { get; init; }

        public long Token { get; init; }

        public DateTimeOffset Deadline { get; init; }

        public Todo? ExpectedPostImage { get; set; }

        public (string Prop, object? Value)[]? ExpectedDiffs { get; set; }

        public (string Prop, object? Value)[]? EpochDiffs { get; set; }

        public ModelOwnPropDiff[]? EpochOwnDiffs { get; set; }

        public bool MatchesInitialSynced { get; set; }

        public bool EpochMatchesInitialSynced { get; set; }

        public bool SupersedesPendingInsert { get; set; }

        public bool UpstreamRemoveObserved { get; set; }

        public bool EchoObserved { get; set; }

        public bool IsCompletedOverlay { get; set; }

        public LiveTransaction? Transaction { get; set; }
    }

    private sealed class ModelOwnPropDiff(string prop, object? preValue, object? expectedValue, bool matchesBaseline)
    {
        public string Prop { get; } = prop;

        public object? PreValue { get; } = preValue;

        public object? ExpectedValue { get; } = expectedValue;

        public bool MatchesBaseline { get; set; } = matchesBaseline;

        public bool PropEchoObserved { get; set; }
    }

    private sealed class FuzzFailure() : Exception("handler failed");

    private sealed class Run(int seed)
    {
        private readonly Random _rng = new(seed);
        private readonly List<ModelTx> _active = [];

        // Independent of the overlay model: keys deleted locally whose removal hasn't been seen upstream since.
        private readonly HashSet<int> _awaitingUpstreamRemoval = [];
        private ModelTx? _nextPlan;
        private long _order;
        private long _nextToken = 1;
        private string _user = "a";
        private bool _admin;
        private Host _host = null!;
        private Scope _scope = null!;
        private ReactiveVar<int> _threshold = null!;
        private readonly List<View> _view = [];
        private IObservableCache<LiveItem<Todo>, int> _meta = null!;
        private IObservableCache<Todo, int> _rows = null!;
        private IObservableCache<Project, int> _projectRows = null!;
        private Exception? _pipelineError;

        public int Step { get; private set; }

        public List<string> Log { get; } = [];

        public async Task Execute()
        {
            _host = Host.Create(
                t => t
                    .VisibleWhen((context, row) => !row.Secret || context.User.HasClaim("admin", "1"))
                    .FenceTimeout(FenceTimeout)
                    .OnInsert(Handle)
                    .OnUpdate(Handle)
                    .OnDelete(Handle),
                userDependent: true,
                manualIdentity: true);
            try
            {
                foreach (var key in SourceKeys)
                {
                    _host.Todos[key].Reset(Enumerable.Range(0, _rng.Next(0, 6)).Select(_ => RandomRow()).DistinctBy(r => r.Id));
                }

                _host.Projects.Default.Reset([new Project(1, "One"), new Project(2, "Two")]);
                _scope = _host.CreateScope();
                _scope.Identity.Set(TestIdentity.Principal(_user, _admin));
                _threshold = new ReactiveVar<int>(0);
                // Many-to-one join keyed by the child. RightJoin is avoided: in DynamicData 9.5.0 a parent change updates
                // only one of its children (DynamicDataJoinTests); RightJoinMany + TransformMany is correct.
                using var pipeline = _scope.Projects.Connect()
                    .RightJoinMany(
                        _scope.Todos.Connect().Filter(_threshold, (t, min) => t.Value >= min),
                        t => t.ProjectId,
                        (projectId, project, todos) => (Project: project.HasValue ? project.Value.Name : null, Todos: todos))
                    .TransformMany(g => g.Todos.Items.Select(todo => new View(todo.Id, todo.Title, todo.Value, todo.Done, g.Project)), v => v.Id)
                    .SortAndBind(_view, SortExpressionComparer<View>.Ascending(v => v.Id))
                    .Subscribe(_ => { }, ex => _pipelineError = ex);
                _meta = _scope.Todos.ConnectWithMetadata().AsObservableCache();
                _rows = _scope.Todos.Connect().AsObservableCache();
                _projectRows = _scope.Projects.Connect().AsObservableCache();
                Verify("initial");

                for (Step = 1; Step <= Steps; Step++)
                {
                    await RandomStep();
                }

                _meta.Dispose();
                _rows.Dispose();
                _projectRows.Dispose();
                pipeline.Dispose();
                _scope.Dispose();
                foreach (var key in SourceKeys)
                {
                    // A completion still leaving the scope's gate on another thread may be the one that lets go of the source.
                    Assert.True(SpinWait.SpinUntil(() => _host.Todos[key].SubscriberCount == 0, TimeSpan.FromSeconds(30)), $"source {key} still has a subscriber");
                }
            }
            finally
            {
                _threshold?.Dispose();
                _host.Dispose();
            }
        }

        private Task Handle(MutationContext<Todo, int> context)
        {
            var plan = _nextPlan ?? throw new InvalidOperationException("Handler called without a plan (an invisible or missing key reached a handler).");
            _nextPlan = null;
            plan.Transaction = context.Transaction;
            return plan.Plan switch
            {
                Plan.Succeed => Task.CompletedTask,
                Plan.Throw => throw new FuzzFailure(),
                Plan.Gate => plan.Gate!.Task,
                _ => context.WaitForTxAsync(plan.Token),
            };
        }

        private async Task RandomStep()
        {
            var roll = _rng.Next(100);
            switch (roll)
            {
                case < 15:
                    UpstreamUpsert(_user);
                    break;
                case < 19:
                    UpstreamUpsert(SourceKeys[_rng.Next(SourceKeys.Length)]);
                    break;
                case < 26:
                    UpstreamDelete();
                    break;
                case < 30:
                    UpstreamReset();
                    break;
                case < 34:
                    ProjectChange();
                    break;
                case < 38:
                    _threshold.Value = _rng.Next(0, 4);
                    Record($"threshold {_threshold.Value}");
                    break;
                case < 41:
                    SwitchUser();
                    break;
                case < 44:
                    _admin = !_admin;
                    Record($"refresh {_user} admin={_admin}");
                    _scope.Identity.Set(TestIdentity.Principal(_user, _admin));
                    break;
                case < 56:
                    Mutate(Kind.Insert);
                    break;
                case < 70:
                    Mutate(Kind.Update);
                    break;
                case < 76:
                    Mutate(Kind.Delete);
                    break;
                case < 84:
                    await ResolveGate();
                    break;
                case < 93:
                    await CommitFence();
                    break;
                default:
                    await AdvanceTime();
                    break;
            }

            Verify(Log.Count > 0 ? Log[^1] : "?");
        }

        // ---- upstream -------------------------------------------------------------------------------------------

        private Todo RandomRow(int? id = null) => new(
            id ?? _rng.Next(1, MaxKey + 1),
            Titles[_rng.Next(Titles.Length)],
            _rng.Next(2) == 0,
            _rng.Next(0, 4),
            _rng.Next(10) == 0,
            _rng.Next(0, 5));

        private void UpstreamUpsert(string source)
        {
            var rows = Enumerable.Range(0, _rng.Next(1, 4)).Select(_ => RandomRow()).DistinctBy(r => r.Id).ToList();
            var prevById = source == _user ? new Dictionary<int, Todo>(_host.Todos[source].Rows) : null;
            Record($"upsert[{source}] {string.Join(", ", rows)}");
            _host.Todos[source].Upsert(rows);
            if (source == _user)
            {
                foreach (var r in rows)
                {
                    if (!prevById!.TryGetValue(r.Id, out var prev) || prev != r)
                    {
                        ObserveUpstream(r.Id);
                    }
                }
            }
        }

        private void UpstreamDelete()
        {
            var keys = Enumerable.Range(0, _rng.Next(1, 3)).Select(_ => _rng.Next(1, MaxKey + 1)).Distinct().ToList();
            Record($"delete[{_user}] {string.Join(", ", keys)}");
            _host.Todos[_user].Delete(keys);
            foreach (var k in keys)
            {
                ObserveRemoval(k);
                ObserveUpstream(k);
            }
        }

        private void UpstreamReset()
        {
            var before = new Dictionary<int, Todo>(_host.Todos[_user].Rows);
            var rows = new List<Todo>();
            foreach (var row in before.Values)
            {
                var roll = _rng.Next(10);
                if (roll < 6)
                {
                    rows.Add(row with { });
                }
                else if (roll < 8)
                {
                    rows.Add(RandomRow(row.Id));
                }
            }

            rows.AddRange(Enumerable.Range(0, _rng.Next(0, 3)).Select(_ => RandomRow()));
            rows = [.. rows.DistinctBy(r => r.Id)];
            var afterById = rows.ToDictionary(r => r.Id);
            Record($"reset[{_user}] {string.Join(", ", rows)}");
            _host.Todos[_user].Reset(rows);
            var activeKeys = _active.Select(t => t.Key).Distinct().ToList();
            foreach (var k in before.Keys.Concat(afterById.Keys).Concat(activeKeys).Distinct())
            {
                var hadBefore = before.TryGetValue(k, out var bRow);
                var hasAfter = afterById.TryGetValue(k, out var aRow);
                if (!hasAfter)
                {
                    ObserveRemoval(k);
                }

                if (hadBefore != hasAfter || (hadBefore && bRow != aRow) || !hasAfter)
                {
                    ObserveUpstream(k);
                }
            }
        }

        private void ProjectChange()
        {
            var id = _rng.Next(1, 4);
            if (_rng.Next(3) == 0)
            {
                Record($"project delete {id}");
                _host.Projects.Default.Delete(id);
            }
            else
            {
                var project = new Project(id, Titles[_rng.Next(Titles.Length)]);
                Record($"project upsert {project}");
                _host.Projects.Default.Upsert(project);
            }
        }

        private void SwitchUser()
        {
            var next = SourceKeys.Where(k => k != _user).ElementAt(_rng.Next(SourceKeys.Length - 1));
            Record($"switch {_user} -> {next}");
            var failed = _active.Where(t => !t.IsCompletedOverlay).ToList();
            _active.Clear();
            _awaitingUpstreamRemoval.Clear();
            _user = next;
            _scope.Identity.Set(TestIdentity.Principal(_user, _admin));
            foreach (var tx in failed)
            {
                Count("identity-failed");
                Assert.Equal(LiveTransactionState.Failed, tx.Transaction!.State);
                Assert.IsType<LiveContextChangedException>(tx.Transaction.IsPersisted.Exception?.InnerException);
            }
        }

        // ---- mutations ------------------------------------------------------------------------------------------

        private void Mutate(Kind kind)
        {
            var roll = _rng.Next(100);
            var plan = roll switch
            {
                < 15 => Plan.Succeed,
                < 25 => Plan.Throw,
                < 65 => Plan.Gate,
                _ => Plan.Fence,
            };
            var row = kind == Kind.Insert ? RandomRow() : null;
            var key = row?.Id ?? _rng.Next(1, MaxKey + 1);
            var change = kind == Kind.Update ? Changes[_rng.Next(Changes.Length)] : default;
            var model = new ModelTx
            {
                Order = ++_order,
                Key = key,
                Kind = kind,
                Row = row,
                Change = change.Change,
                Plan = plan,
                Gate = plan == Plan.Gate ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null,
                Token = plan == Plan.Fence ? _nextToken++ : 0,
                Deadline = _host.Time.GetUtcNow() + FenceTimeout,
            };
            Record($"{kind} {key} {row}{change.Name} plan={plan} token={model.Token}");

            var effectiveBefore = Effective(key).Row;
            var expectRejection = kind == Kind.Insert ? !IsVisible(row!) : effectiveBefore is not { } current || !IsVisible(current);
            _nextPlan = model;
            if (expectRejection)
            {
                Assert.Throws<KeyNotFoundException>(() => kind switch
                {
                    Kind.Insert => _scope.Todos.Insert(row!),
                    Kind.Update => _scope.Todos.Update(key, change.Change),
                    _ => _scope.Todos.Delete(key),
                });
                Assert.Same(model, _nextPlan);
                _nextPlan = null;
                Count("rejected");
                return;
            }

            if (kind == Kind.Update)
            {
                var expectedPost = change.Change(effectiveBefore!);
                var hasBase = HasSyncedUpdateBase(key, out var syncedBase);
                var diffs = hasBase ? ComputeTodoDiffs(syncedBase!, effectiveBefore!, expectedPost) : null;
                Todo? insertBase = null;
                var hasInsertBase = !hasBase && TryGetInsertEpochBase(key, out insertBase);
                var epochDiffs = hasInsertBase
                    ? ComputeTodoDiffs(insertBase!, effectiveBefore!, expectedPost)
                    : null;
                _host.Todos[_user].Rows.TryGetValue(key, out var initSynced);
                var epochOwnDiffs = hasInsertBase
                    ? ComputeOwnEpochTodoDiffs(insertBase!, initSynced, effectiveBefore!, expectedPost)
                    : null;
                model.ExpectedPostImage = expectedPost;
                model.ExpectedDiffs = diffs;
                model.EpochDiffs = epochDiffs;
                model.EpochOwnDiffs = epochOwnDiffs;
                if (initSynced is not null)
                {
                    model.MatchesInitialSynced = initSynced == expectedPost || MatchesTodoDiffs(initSynced, diffs);
                    model.EpochMatchesInitialSynced = MatchesTodoDiffs(initSynced, epochDiffs);
                }
            }
            else if (kind == Kind.Delete)
            {
                model.SupersedesPendingInsert = _active.Any(t => t.Key == key && !t.IsCompletedOverlay && t.Kind == Kind.Insert);
            }

            var tx = kind switch
            {
                Kind.Insert => _scope.Todos.Insert(row!),
                Kind.Update => _scope.Todos.Update(key, change.Change),
                _ => _scope.Todos.Delete(key),
            };
            Assert.Null(_nextPlan);
            Assert.Same(tx, model.Transaction);
            if (kind == Kind.Delete && plan != Plan.Throw)
            {
                _awaitingUpstreamRemoval.Add(key);
            }

            switch (plan)
            {
                case Plan.Succeed:
                    Assert.Equal(LiveTransactionState.Completed, tx.State);
                    model.IsCompletedOverlay = true;
                    _active.Add(model);
                    TryRetireSettledEpochEchoes(key);
                    PruneCompletedOverlays(key);
                    break;
                case Plan.Throw:
                    Assert.Equal(LiveTransactionState.Failed, tx.State);
                    break;
                default:
                    Assert.Equal(LiveTransactionState.Persisting, tx.State);
                    if (_active.Any(t => !t.IsCompletedOverlay && t.Key == key))
                    {
                        Count("stacked");
                    }

                    _active.Add(model);
                    break;
            }
        }

        private async Task ResolveGate()
        {
            var gates = _active.Where(t => !t.IsCompletedOverlay && t.Plan == Plan.Gate).ToList();
            if (gates.Count == 0)
            {
                Record("resolve gate: none");
                return;
            }

            var tx = gates[_rng.Next(gates.Count)];
            var succeed = _rng.Next(10) < 7;
            Record($"resolve gate #{tx.Order} key={tx.Key} {(succeed ? "ok" : "fail")}");
            if (succeed)
            {
                tx.Gate!.SetResult();
            }
            else
            {
                tx.Gate!.SetException(new FuzzFailure());
            }

            await AsyncAssert.Settled(tx.Transaction!.IsPersisted);
            Assert.Equal(succeed ? LiveTransactionState.Completed : LiveTransactionState.Failed, tx.Transaction.State);
            Settle(tx);
        }

        private async Task CommitFence()
        {
            var fences = _active.Where(t => !t.IsCompletedOverlay && t.Plan == Plan.Fence).ToList();
            if (fences.Count == 0)
            {
                Record("commit fence: none");
                return;
            }

            var tx = fences[_rng.Next(fences.Count)];
            var sync = _host.Todos[_user];
            var hadKeyBeforeMirror = sync.Rows.TryGetValue(tx.Key, out var rowBeforeMirror);
            var mirror = Effective(tx.Key).Row;
            var variant = _rng.Next(10);
            Record($"commit fence #{tx.Order} key={tx.Key} token={tx.Token} variant={variant} mirror={mirror}");
            if (variant < 4)
            {
                // The write syncs first, then its token: compare in between (the transaction is still pending).
                WriteMirror(sync, tx.Key, mirror);
                if (mirror is null)
                {
                    ObserveRemoval(tx.Key);
                    ObserveUpstream(tx.Key);
                }
                else if (mirror is not null && (!hadKeyBeforeMirror || rowBeforeMirror != mirror))
                {
                    ObserveUpstream(tx.Key);
                }

                Verify("mirror written, fence pending");
                Count("mirror-two-step");
                sync.CompleteTx(tx.Token);
            }
            else if (variant < 8)
            {
                WriteMirror(sync, tx.Key, mirror, tx.Token);
                if (mirror is null)
                {
                    ObserveRemoval(tx.Key);
                    ObserveUpstream(tx.Key);
                }
                else if (mirror is not null && (!hadKeyBeforeMirror || rowBeforeMirror != mirror))
                {
                    ObserveUpstream(tx.Key);
                }
            }
            else
            {
                sync.CompleteTx(tx.Token);
            }

            await AsyncAssert.Settled(tx.Transaction!.IsPersisted);
            Assert.Equal(LiveTransactionState.Completed, tx.Transaction.State);
            Settle(tx);
        }

        private static void WriteMirror(Testing.InMemoryLiveSync<Todo, int> sync, int key, Todo? row, params long[] tokens)
        {
            if (row is null)
            {
                sync.Delete([key], tokens);
            }
            else
            {
                sync.Upsert([row with { }], tokens);
            }
        }

        private async Task AdvanceTime()
        {
            var by = TimeSpan.FromSeconds(_rng.Next(1, 7));
            _host.Time.Advance(by);
            var now = _host.Time.GetUtcNow();
            var expired = _active.Where(t => !t.IsCompletedOverlay && t.Plan == Plan.Fence && t.Deadline <= now).ToList();
            Record($"advance {by.TotalSeconds}s -> timeouts {string.Join(", ", expired.Select(t => $"#{t.Order}"))}");
            foreach (var tx in expired)
            {
                await AsyncAssert.Settled(tx.Transaction!.IsPersisted);
                Assert.Equal(LiveTransactionState.Failed, tx.Transaction.State);
                Assert.IsType<TimeoutException>(tx.Transaction.IsPersisted.Exception?.InnerException);
                Settle(tx);
            }

            foreach (var tx in _active.Where(t => !t.IsCompletedOverlay && t.Plan == Plan.Fence))
            {
                Assert.Equal(LiveTransactionState.Persisting, tx.Transaction!.State);
            }
        }

        /// <summary>Model of completion and rollback: retain completed overlays only behind an active insert/delete.</summary>
        private void Settle(ModelTx tx)
        {
            Count(tx.Transaction!.State == LiveTransactionState.Failed ? (tx.Transaction.IsPersisted.Exception?.InnerException is TimeoutException ? "timeout" : "failed") : "completed");
            var removedMinOrder = long.MaxValue;
            if (tx.Transaction!.State == LiveTransactionState.Completed)
            {
                tx.IsCompletedOverlay = true;
                if (tx.Plan == Plan.Fence && tx.Kind == Kind.Delete && !_host.Todos[_user].Rows.ContainsKey(tx.Key))
                {
                    tx.UpstreamRemoveObserved = true;
                    _awaitingUpstreamRemoval.Remove(tx.Key);
                }
            }
            else
            {
                removedMinOrder = tx.Order;
                _active.Remove(tx);
            }

            if (tx.Transaction!.State == LiveTransactionState.Failed)
            {
                foreach (var pending in _active.Where(o => o.Key == tx.Key && !o.IsCompletedOverlay && o.Transaction!.State == LiveTransactionState.Pending).ToList())
                {
                    removedMinOrder = Math.Min(removedMinOrder, pending.Order);
                    _active.Remove(pending);
                }

                TryRetireSettledEpochEchoes(tx.Key);
                PruneCompletedOverlays(tx.Key);
                if (RefreshModelExpectations(tx.Key, removedMinOrder))
                {
                    ObserveUpstream(tx.Key);
                }
            }
            else
            {
                TryRetireSettledEpochEchoes(tx.Key);
                PruneCompletedOverlays(tx.Key);
            }
        }

        private bool RefreshModelExpectations(int key, long removedMinOrder)
        {
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            if (list.Count == 0)
            {
                return false;
            }

            var synced = _host.Todos[_user].Rows.TryGetValue(key, out var s) ? s : null;
            Todo? current = synced;
            Todo? syncedBase = synced;
            Todo? insertEpochBase = null;
            var replacedSyncedRow = false;
            var changed = false;
            for (var i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (entry.IsCompletedOverlay && !replacedSyncedRow && !HasActiveTombstone(list, i))
                {
                    continue;
                }

                switch (entry.Kind)
                {
                    case Kind.Insert:
                        replacedSyncedRow = true;
                        current = entry.Row;
                        syncedBase = null;
                        insertEpochBase = entry.Row;
                        break;
                    case Kind.Delete:
                        replacedSyncedRow = true;
                        current = null;
                        syncedBase = null;
                        insertEpochBase = null;
                        break;
                    case Kind.Update:
                        if (current is null)
                        {
                            continue;
                        }

                        if (entry.Order < removedMinOrder)
                        {
                            current = entry.ExpectedPostImage ?? entry.Change!(current);
                            continue;
                        }

                        changed = true;
                        var after = entry.Change!(current);
                        entry.ExpectedPostImage = after;
                        if (syncedBase is not null)
                        {
                            entry.ExpectedDiffs = ComputeTodoDiffs(syncedBase, current, after);
                            entry.EpochDiffs = null;
                            entry.EpochOwnDiffs = null;
                        }
                        else if (insertEpochBase is not null)
                        {
                            entry.ExpectedDiffs = null;
                            entry.EpochDiffs = ComputeTodoDiffs(insertEpochBase, current, after);
                            entry.EpochOwnDiffs = ComputeOwnEpochTodoDiffs(insertEpochBase, synced, current, after);
                        }
                        else
                        {
                            entry.ExpectedDiffs = null;
                            entry.EpochDiffs = null;
                            entry.EpochOwnDiffs = null;
                        }

                        if (synced is not null)
                        {
                            var matches = (entry.ExpectedPostImage is not null && synced == entry.ExpectedPostImage) || MatchesTodoDiffs(synced, entry.ExpectedDiffs);
                            entry.MatchesInitialSynced = matches;
                            entry.EpochMatchesInitialSynced = MatchesTodoDiffs(synced, entry.EpochDiffs);
                        }
                        else
                        {
                            entry.MatchesInitialSynced = false;
                            entry.EpochMatchesInitialSynced = false;
                        }

                        current = after;
                        break;
                }
            }

            return changed;
        }

        private void PruneCompletedOverlays(int key)
        {
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            var hasPrecedingReplace = false;
            for (var i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (entry.IsCompletedOverlay)
                {
                    if (!hasPrecedingReplace && !HasActiveTombstone(list, i))
                    {
                        _active.Remove(entry);
                    }
                }
                else if (entry.Kind != Kind.Update)
                {
                    hasPrecedingReplace = true;
                }
            }
        }

        private static bool HasActiveTombstone(List<ModelTx> list, int index)
        {
            var entry = list[index];
            if (entry.Kind != Kind.Delete || !entry.SupersedesPendingInsert)
            {
                return false;
            }

            for (var k = index + 1; k < list.Count; k++)
            {
                if (list[k].Kind != Kind.Update)
                {
                    return false;
                }
            }

            if (!entry.UpstreamRemoveObserved)
            {
                return true;
            }

            for (var k = 0; k < index; k++)
            {
                if (!list[k].IsCompletedOverlay)
                {
                    return true;
                }
            }

            return false;
        }

        private void ObserveRemoval(int key)
        {
            _awaitingUpstreamRemoval.Remove(key);
            RecordUpstreamRemove(key);
        }

        private void RecordUpstreamRemove(int key)
        {
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            var last = list.LastOrDefault(t => t.Kind != Kind.Update);
            if (last is { Kind: Kind.Delete })
            {
                last.UpstreamRemoveObserved = true;
            }
        }

        private bool TryGetInsertEpochBase(int key, out Todo? insertBase)
        {
            insertBase = null;
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            var startIndex = 0;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].EchoObserved)
                {
                    startIndex = i + 1;
                    break;
                }
            }

            var replaced = false;
            Todo? current = null;
            for (var i = startIndex; i < list.Count; i++)
            {
                var tx = list[i];
                var retainTombstone = HasActiveTombstone(list, i);
                if (tx.IsCompletedOverlay && !replaced && !retainTombstone)
                {
                    continue;
                }

                if (tx.Kind == Kind.Insert)
                {
                    replaced = true;
                    current = tx.Row;
                }
                else if (tx.Kind == Kind.Delete)
                {
                    replaced = true;
                    current = null;
                }
            }

            insertBase = current;
            return current is not null;
        }

        private void TryRetireSettledEpochEchoes(int key)
        {
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();

            // A property echo holds only while synced still shows it (recomputed each time, gone with the key).
            foreach (var d in list.SelectMany(t => t.EpochOwnDiffs ?? []))
            {
                d.PropEchoObserved = false;
            }

            if (!_host.Todos[_user].Rows.TryGetValue(key, out var synced))
            {
                return;
            }

            var startIndex = 0;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].EchoObserved)
                {
                    startIndex = i + 1;
                    break;
                }
            }

            var retireUpTo = -1;
            for (var i = startIndex; i < list.Count; i++)
            {
                var candidate = list[i];
                if (candidate.Kind != Kind.Update)
                {
                    if (!candidate.IsCompletedOverlay || HasActiveTombstone(list, i))
                    {
                        break;
                    }

                    continue;
                }

                if (!candidate.EpochMatchesInitialSynced && MatchesTodoDiffs(synced, candidate.EpochDiffs))
                {
                    retireUpTo = i;
                }
            }

            for (var i = 0; i <= retireUpTo; i++)
            {
                list[i].EchoObserved = true;
            }

            if (retireUpTo >= 0)
            {
                startIndex = retireUpTo + 1;
            }

            for (var i = startIndex; i < list.Count; i++)
            {
                var candidate = list[i];
                if (candidate.Kind != Kind.Update)
                {
                    if (!candidate.IsCompletedOverlay || HasActiveTombstone(list, i))
                    {
                        break;
                    }

                    continue;
                }

                if (candidate.EpochOwnDiffs is not { Length: > 0 } ownProps)
                {
                    continue;
                }

                foreach (var d in ownProps)
                {
                    if (d.MatchesBaseline || !Equals(GetTodoProp(synced, d.Prop), d.ExpectedValue))
                    {
                        continue;
                    }

                    for (var k = 0; k <= i; k++)
                    {
                        if (list[k].EpochOwnDiffs is { } earlierProps)
                        {
                            foreach (var ep in earlierProps)
                            {
                                if (ep.Prop == d.Prop)
                                {
                                    ep.PropEchoObserved = true;
                                }
                            }
                        }
                    }
                }
            }
        }

        // ---- oracle ---------------------------------------------------------------------------------------------

        private bool IsVisible(Todo row) => !row.Secret || _admin;

        private bool HasSyncedUpdateBase(int key, out Todo? syncedBase)
        {
            if (!_host.Todos[_user].Rows.TryGetValue(key, out syncedBase))
            {
                return false;
            }

            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].EchoObserved)
                {
                    break;
                }

                if (HasActiveTombstone(list, i))
                {
                    return false;
                }

                if (list[i].IsCompletedOverlay)
                {
                    continue;
                }

                if (list[i].Kind != Kind.Update)
                {
                    return false;
                }
            }

            return true;
        }

        private static ModelOwnPropDiff[] ComputeOwnEpochTodoDiffs(Todo insertBase, Todo? initSynced, Todo before, Todo after)
        {
            var list = new List<ModelOwnPropDiff>();
            void Check(string prop, object? baseVal, object? initVal, object? bVal, object? aVal)
            {
                if (!Equals(bVal, aVal))
                {
                    var matchesBase = Equals(baseVal, aVal) || (initSynced is not null && Equals(initVal, aVal));
                    list.Add(new ModelOwnPropDiff(prop, bVal, aVal, matchesBase));
                }
            }

            Check("Title", insertBase.Title, initSynced?.Title, before.Title, after.Title);
            Check("Done", insertBase.Done, initSynced?.Done, before.Done, after.Done);
            Check("ProjectId", insertBase.ProjectId, initSynced?.ProjectId, before.ProjectId, after.ProjectId);
            Check("Secret", insertBase.Secret, initSynced?.Secret, before.Secret, after.Secret);
            Check("Value", insertBase.Value, initSynced?.Value, before.Value, after.Value);
            return [.. list];
        }

        private static object? GetTodoProp(Todo row, string prop) => prop switch
        {
            "Title" => row.Title,
            "Done" => row.Done,
            "ProjectId" => row.ProjectId,
            "Secret" => row.Secret,
            "Value" => row.Value,
            _ => null,
        };

        private static Todo SetTodoProp(Todo row, string prop, object? value) => prop switch
        {
            "Title" => row with { Title = (string)value! },
            "Done" => row with { Done = (bool)value! },
            "ProjectId" => row with { ProjectId = (int)value! },
            "Secret" => row with { Secret = (bool)value! },
            "Value" => row with { Value = (int)value! },
            _ => row,
        };

        private static (string Prop, object? Value)[] ComputeTodoDiffs(Todo syncedBase, Todo before, Todo after)
        {
            var list = new List<(string, object?)>();
            if (syncedBase.Title != after.Title || before.Title != after.Title) list.Add(("Title", after.Title));
            if (syncedBase.Done != after.Done || before.Done != after.Done) list.Add(("Done", after.Done));
            if (syncedBase.ProjectId != after.ProjectId || before.ProjectId != after.ProjectId) list.Add(("ProjectId", after.ProjectId));
            if (syncedBase.Secret != after.Secret || before.Secret != after.Secret) list.Add(("Secret", after.Secret));
            if (syncedBase.Value != after.Value || before.Value != after.Value) list.Add(("Value", after.Value));
            return [.. list];
        }

        private static bool MatchesTodoDiffs(Todo row, (string Prop, object? Value)[]? diffs)
        {
            if (diffs is not { Length: > 0 })
            {
                return false;
            }

            foreach (var (prop, expected) in diffs)
            {
                var actual = prop switch
                {
                    "Title" => (object?)row.Title,
                    "Done" => row.Done,
                    "ProjectId" => row.ProjectId,
                    "Secret" => row.Secret,
                    "Value" => row.Value,
                    _ => null,
                };
                if (!Equals(actual, expected))
                {
                    return false;
                }
            }

            return true;
        }

        private void ObserveUpstream(int key)
        {
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            foreach (var tx in list)
            {
                tx.EchoObserved = false;
                if (tx.EpochOwnDiffs is { } own)
                {
                    foreach (var d in own)
                    {
                        d.PropEchoObserved = false;
                    }
                }
            }

            if (!_host.Todos[_user].Rows.TryGetValue(key, out var synced))
            {
                foreach (var tx in list)
                {
                    tx.MatchesInitialSynced = false;
                    tx.EpochMatchesInitialSynced = false;
                    if (tx.EpochOwnDiffs is { } ownProps)
                    {
                        foreach (var d in ownProps)
                        {
                            d.MatchesBaseline = false;
                        }
                    }
                }

                PruneCompletedOverlays(key);
                return;
            }

            var retireUpTo = -1;
            for (var i = 0; i < list.Count; i++)
            {
                var candidate = list[i];
                if (candidate.Kind != Kind.Update)
                {
                    continue;
                }

                var exact = candidate.ExpectedPostImage is not null && synced == candidate.ExpectedPostImage;
                var diff = MatchesTodoDiffs(synced, candidate.ExpectedDiffs);
                var matches = exact || diff;
                if (candidate.MatchesInitialSynced && !matches)
                {
                    candidate.MatchesInitialSynced = false;
                }

                if (candidate.EpochMatchesInitialSynced && !MatchesTodoDiffs(synced, candidate.EpochDiffs))
                {
                    candidate.EpochMatchesInitialSynced = false;
                }

                if (candidate.EpochOwnDiffs is { } candOwnProps)
                {
                    foreach (var d in candOwnProps)
                    {
                        if (d.MatchesBaseline && !Equals(GetTodoProp(synced, d.Prop), d.ExpectedValue))
                        {
                            d.MatchesBaseline = false;
                        }
                    }
                }

                if (!candidate.MatchesInitialSynced && matches)
                {
                    retireUpTo = i;
                }
            }

            for (var i = 0; i <= retireUpTo; i++)
            {
                list[i].EchoObserved = true;
            }

            TryRetireSettledEpochEchoes(key);
            PruneCompletedOverlays(key);
        }

        /// <summary>§6.3 + §6.4 from scratch: synced row, retiring echoed updates and earlier entries, then remaining active transactions in creation order.</summary>
        private (Todo? Row, bool Optimistic) Effective(int key)
        {
            var row = _host.Todos[_user].Rows.TryGetValue(key, out var synced) ? synced : null;
            var optimistic = false;
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            var startIndex = 0;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].EchoObserved)
                {
                    optimistic = list.Take(i + 1).Any(t => !t.IsCompletedOverlay);
                    startIndex = i + 1;
                    break;
                }
            }

            var replacedSyncedRow = false;
            for (var i = startIndex; i < list.Count; i++)
            {
                var tx = list[i];
                if (tx.IsCompletedOverlay && !replacedSyncedRow && !HasActiveTombstone(list, i))
                {
                    continue;
                }

                switch (tx.Kind)
                {
                    case Kind.Insert:
                        row = tx.Row;
                        replacedSyncedRow = true;
                        if (!tx.IsCompletedOverlay)
                        {
                            optimistic = true;
                        }

                        break;
                    case Kind.Update when row is not null:
                        var ownProps = !replacedSyncedRow ? tx.EpochOwnDiffs : null;
                        var observedCount = ownProps?.Count(d => d.PropEchoObserved) ?? 0;
                        if (ownProps is { Length: > 0 } && observedCount == ownProps.Length)
                        {
                            if (!tx.IsCompletedOverlay)
                            {
                                optimistic = true;
                            }

                            break;
                        }

                        var beforeRow = row;
                        var inputRow = beforeRow;
                        if (observedCount > 0 && ownProps is not null)
                        {
                            foreach (var d in ownProps)
                            {
                                if (d.PropEchoObserved)
                                {
                                    inputRow = SetTodoProp(inputRow, d.Prop, d.PreValue);
                                }
                            }
                        }

                        var changed = tx.Change!(inputRow);
                        if (observedCount > 0 && ownProps is not null)
                        {
                            foreach (var d in ownProps)
                            {
                                if (d.PropEchoObserved)
                                {
                                    changed = SetTodoProp(changed, d.Prop, GetTodoProp(beforeRow, d.Prop));
                                }
                            }
                        }

                        row = changed;
                        if (!tx.IsCompletedOverlay)
                        {
                            optimistic = true;
                        }

                        break;
                    case Kind.Delete:
                        row = null;
                        replacedSyncedRow = true;
                        if (!tx.IsCompletedOverlay)
                        {
                            optimistic = true;
                        }

                        break;
                }
            }

            return (row, optimistic);
        }

        private void Verify(string what)
        {
            using (((ILiveScopedTable)_scope.Todos).Scope.Enter())
            {
            }

            Assert.Null(_pipelineError);
            var keys = _host.Todos[_user].Rows.Keys.Concat(_active.Select(t => t.Key)).Distinct();
            var expectedMeta = keys
                .Select(k => (Key: k, Effective: Effective(k)))
                .Where(e => e.Effective.Row is { } row && IsVisible(row))
                .Select(e => (e.Key, Row: e.Effective.Row!, e.Effective.Optimistic))
                .OrderBy(e => e.Key)
                .ToList();
            var projects = _host.Projects.Default.Rows;
            foreach (var id in Enumerable.Range(1, 3))
            {
                Assert.Equal(projects.GetValueOrDefault(id), _projectRows.Lookup(id).HasValue ? _projectRows.Lookup(id).Value : null);
            }

            var expectedView = expectedMeta
                .Where(e => e.Row.Value >= _threshold.Value)
                .Select(e => new View(e.Row.Id, e.Row.Title, e.Row.Value, e.Row.Done, projects.TryGetValue(e.Row.ProjectId, out var p) ? p.Name : null))
                .OrderBy(v => v.Id)
                .ToList();

            var actualMeta = _meta.KeyValues.OrderBy(p => p.Key).Select(p => (p.Key, Row: p.Value.Value, p.Value.IsOptimistic)).ToList();
            var actualRows = _rows.KeyValues.OrderBy(p => p.Key).Select(p => (p.Key, Row: p.Value)).ToList();

            Assert.True(expectedMeta.SequenceEqual(actualMeta), $"metadata differs after '{what}'\nexpected: {string.Join("; ", expectedMeta)}\nactual:   {string.Join("; ", actualMeta)}");
            Assert.True(expectedMeta.Select(e => (e.Key, e.Row)).SequenceEqual(actualRows), $"rows differ after '{what}'");
            Assert.True(expectedView.SequenceEqual(_view), $"view differs after '{what}'\nexpected: {string.Join("; ", expectedView)}\nactual:   {string.Join("; ", _view)}");
            Assert.Equal(_active.Count(t => !t.IsCompletedOverlay), _scope.Todos.PendingCount);
            Assert.True(_scope.Todos.IsSynced);

            // Model-independent check: once nothing is pending on a key, and any local delete of it has been followed by
            // an upstream removal, the key shows exactly when the synced row does (no tombstone may outlive that).
            // Also, an uncompleted Insert with no subsequent Delete on that key must never vanish from Lookup when visible.
            var synced = _host.Todos[_user].Rows;
            foreach (var k in Enumerable.Range(1, MaxKey))
            {
                var keyEntries = _active.Where(t => t.Key == k).OrderBy(t => t.Order).ToList();
                var lastPendingInsert = keyEntries.FindLastIndex(t => !t.IsCompletedOverlay && t.Kind == Kind.Insert);
                if (lastPendingInsert >= 0 && !keyEntries.Skip(lastPendingInsert + 1).Any(t => t.Kind == Kind.Delete))
                {
                    var eff = Effective(k);
                    if (eff.Row is not null && IsVisible(eff.Row))
                    {
                        Assert.True(_scope.Todos.Lookup(k).HasValue, $"pending insert for key {k} vanished after '{what}'");
                    }
                }

                if (_active.Any(t => t.Key == k && !t.IsCompletedOverlay) || _awaitingUpstreamRemoval.Contains(k))
                {
                    continue;
                }

                var shouldShow = synced.TryGetValue(k, out var syncedRow) && IsVisible(syncedRow);
                Assert.True(shouldShow == _rows.Lookup(k).HasValue, $"key {k} {(shouldShow ? "hidden" : "shown")} with nothing pending after '{what}'");
            }

            var probe = _rng.Next(1, MaxKey + 1);
            var expected = expectedMeta.Where(e => e.Key == probe).Select(e => e.Row).FirstOrDefault();
            var actual = _scope.Todos.Lookup(probe);
            Assert.Equal(expected, actual.HasValue ? actual.Value : null);
        }

        private void Record(string entry) => Log.Add($"[{Step}] {entry}");
    }
}
