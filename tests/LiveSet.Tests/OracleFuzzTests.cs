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

        /// <summary>The server's row and the mutations over it when this one was made, with whether each was saved.</summary>
        public Todo? SyncedThen { get; set; }

        public List<(ModelTx Tx, bool Saved)> StackThen { get; set; } = [];

        /// <summary>For an update, the row it was made on and the row it made of it.</summary>
        public Todo? Before { get; set; }

        public Todo? After { get; set; }

        public bool SupersedesPendingInsert { get; set; }

        public bool UpstreamRemoveObserved { get; set; }

        public bool IsCompletedOverlay { get; set; }

        public LiveTransaction? Transaction { get; set; }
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
            var before = new Dictionary<int, Todo>(_host.Todos[source].Rows);
            Record($"upsert[{source}] {string.Join(", ", rows)}");
            _host.Todos[source].Upsert(rows);
            foreach (var row in rows.Where(row => source == _user && before.GetValueOrDefault(row.Id) != row))
            {
                PruneCompletedOverlays(row.Id);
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
                if (!afterById.TryGetValue(k, out var after))
                {
                    ObserveRemoval(k);
                }
                else if (before.GetValueOrDefault(k) != after)
                {
                    PruneCompletedOverlays(k);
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
            model.Before = effectiveBefore;
            model.SyncedThen = _host.Todos[_user].Rows.GetValueOrDefault(key);
            model.StackThen = [.. _active.Where(t => t.Key == key).OrderBy(t => t.Order).Select(t => (t, t.IsCompletedOverlay))];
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
                model.After = change.Change(effectiveBefore!);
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
            var before = sync.Rows.GetValueOrDefault(tx.Key);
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
                }
                else if (before != mirror)
                {
                    PruneCompletedOverlays(tx.Key);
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
                }
                else if (before != mirror)
                {
                    PruneCompletedOverlays(tx.Key);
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
                Remove(tx);
                foreach (var pending in _active.Where(o => o.Key == tx.Key && !o.IsCompletedOverlay && o.Transaction!.State == LiveTransactionState.Pending).ToList())
                {
                    Remove(pending);
                }
            }

            PruneCompletedOverlays(tx.Key);
        }

        /// <summary>A failed mutation never happened: later updates are what they would have been without it.</summary>
        private void Remove(ModelTx tx)
        {
            _active.Remove(tx);
            foreach (var later in _active.Where(t => t.Kind == Kind.Update && !t.IsCompletedOverlay && t.StackThen.Exists(s => s.Tx == tx)).OrderBy(t => t.Order))
            {
                later.StackThen.RemoveAll(s => s.Tx == tx);
                if (Effective(later.SyncedThen, later.StackThen).Row is { } row)
                {
                    later.Before = row;
                    later.After = later.Change!(row);
                }
            }
        }

        private void PruneCompletedOverlays(int key)
        {
            var list = _active.Where(t => t.Key == key).OrderBy(t => t.Order).ToList();
            var hasPrecedingReplace = false;
            var pendingFields = new HashSet<string>();
            for (var i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (entry.IsCompletedOverlay)
                {
                    if (!hasPrecedingReplace && !HasActiveTombstone(list, i) && !Changed(entry).Any(pendingFields.Contains))
                    {
                        _active.Remove(entry);
                    }
                }
                else
                {
                    hasPrecedingReplace |= entry.Kind != Kind.Update;
                    pendingFields.UnionWith(Changed(entry));
                }
            }
        }

        private static readonly string[] Fields = ["Title", "Done", "ProjectId", "Secret", "Value"];

        private static IEnumerable<string> Changed(ModelTx tx) => tx.Kind == Kind.Update
            ? Fields.Where(f => !Equals(GetTodoProp(tx.Before!, f), GetTodoProp(tx.After!, f)))
            : [];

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
            PruneCompletedOverlays(key);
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

        /// <summary>§6.3 from scratch: the synced row, then every active mutation in the order they were made.</summary>
        private (Todo? Row, bool Optimistic) Effective(int key) => Effective(
            _host.Todos[_user].Rows.GetValueOrDefault(key),
            [.. _active.Where(t => t.Key == key).OrderBy(t => t.Order).Select(t => (t, t.IsCompletedOverlay))]);

        private static (Todo? Row, bool Optimistic) Effective(Todo? row, List<(ModelTx Tx, bool Saved)> stack)
        {
            var optimistic = false;
            var replacedSyncedRow = false;
            var pendingFields = new HashSet<string>();
            var list = stack.ConvertAll(s => s.Tx);
            for (var i = 0; i < list.Count; i++)
            {
                var (tx, saved) = stack[i];
                var fields = Changed(tx);
                if (saved && !replacedSyncedRow && !HasActiveTombstone(list, i))
                {
                    if (tx.Kind != Kind.Update)
                    {
                        continue;
                    }

                    // Saved: it only stays over an earlier change of the same field that isn't.
                    fields = fields.Where(pendingFields.Contains);
                }

                switch (tx.Kind)
                {
                    case Kind.Insert:
                        row = tx.Row;
                        replacedSyncedRow = true;
                        break;
                    case Kind.Delete:
                        row = null;
                        replacedSyncedRow = true;
                        break;
                    default:
                        if (row is null)
                        {
                            continue;
                        }

                        foreach (var field in fields.ToList())
                        {
                            row = SetTodoProp(row, field, GetTodoProp(tx.After!, field));
                            if (!saved)
                            {
                                pendingFields.Add(field);
                            }
                        }

                        break;
                }

                optimistic |= !saved;
            }

            return (row, optimistic);
        }

        private bool IsVisible(Todo row) => !row.Secret || _admin;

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
