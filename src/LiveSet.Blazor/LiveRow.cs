using System.Diagnostics;
using DynamicData.Kernel;
using LiveSet.Blazor.Internal;

namespace LiveSet.Blazor;

/// <summary>
/// The live state of a single row watched by key (<c>LiveRow</c>), kept up to date on the component's renderer.
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
[DebuggerDisplay("{Value}")]
public abstract class LiveRow<TRow>
    where TRow : notnull
{
    private protected LiveRow()
    {
    }

    /// <summary>The row's current value, or <see langword="default"/> when <see cref="HasValue"/> is <see langword="false"/>.</summary>
    public TRow? Value { get; private protected set; }

    /// <summary>Whether the row currently exists and is visible in the table.</summary>
    public bool HasValue { get; private protected set; }

    /// <summary>
    /// <see langword="true"/> until the table has reported <see cref="ILiveStatus.IsSynced"/> once; stays cleared after that.
    /// </summary>
    public bool IsLoading { get; private protected set; }

    /// <summary>The stream's or table's error, or <see langword="null"/>.</summary>
    public Exception? Error { get; private protected set; }

    /// <summary>
    /// Completes when <see cref="IsLoading"/> clears, an <see cref="Error"/> arrives, the binding is disposed or
    /// <paramref name="cancellationToken"/> is cancelled. Never throws for stream errors or cancellation.
    /// </summary>
    public abstract Task WaitForLoadAsync(CancellationToken cancellationToken = default);
}

internal sealed class LiveRowBinding<TRow, TKey> : LiveRow<TRow>, ILiveBindingHolder
    where TRow : notnull
    where TKey : notnull
{
    private readonly Binding _binding;

    public LiveRowBinding(
        ILiveTable<TRow, TKey> table,
        TKey rowKey,
        IEqualityComparer<TRow>? comparer,
        object dependencies,
        Func<Action, Task> dispatch,
        Action changed)
    {
        _binding = new Binding(this, table, rowKey, comparer, dependencies, dispatch, changed);
        IsLoading = true;
    }

    LiveBinding ILiveBindingHolder.Binding => _binding;

    public void Dispose() => _binding.Dispose();

    public override Task WaitForLoadAsync(CancellationToken cancellationToken = default) =>
        _binding.WaitForLoadAsync(cancellationToken);

    private sealed class Binding(
        LiveRowBinding<TRow, TKey> owner,
        ILiveTable<TRow, TKey> table,
        TKey rowKey,
        IEqualityComparer<TRow>? comparer,
        object dependencies,
        Func<Action, Task> dispatch,
        Action changed) : LiveBinding(dependencies, dispatch, changed)
    {
        private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IEqualityComparer<TRow> _comparer = comparer ?? EqualityComparer<TRow>.Default;
        private Optional<TRow> _pendingValue;
        private bool _hasPendingValue;
        private Exception? _tableError;
        private Exception? _pipelineError;
        private bool _loadedLatched;

        public async Task WaitForLoadAsync(CancellationToken cancellationToken)
        {
            if (_loaded.Task.IsCompleted)
            {
                return;
            }

            try
            {
                await _loaded.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        protected override void Subscribe()
        {
            var subsetQuery = table is ILiveSubsetTable<TRow, TKey> { SyncMode: not LiveSyncMode.Eager } subsetTable
                ? LiveQueryExtensions.BuildSingleKeyQuery(subsetTable, rowKey)
                : null;
            var status = subsetQuery is not null ? subsetQuery.Sources[0] : table;

            Track(status.IsSyncedChanged.Subscribe(new DelegateObserver<bool>(
                synced =>
                {
                    lock (Gate)
                    {
                        if (synced)
                        {
                            _loadedLatched = true;
                        }
                    }

                    Publish();
                },
                OnStreamError)));

            Track(status.ErrorChanged.Subscribe(new DelegateObserver<Exception?>(
                error =>
                {
                    lock (Gate)
                    {
                        _tableError = error;
                    }

                    Publish();
                },
                OnStreamError)));

            var watched = subsetQuery is not null
                ? subsetQuery.Changes.Watch(rowKey, _comparer)
                : table.Watch(rowKey, _comparer);
            Track(watched.Subscribe(new DelegateObserver<Optional<TRow>>(
                item =>
                {
                    lock (Gate)
                    {
                        _pendingValue = item;
                        _hasPendingValue = true;
                    }

                    Publish();
                },
                OnStreamError)));
        }

        protected override bool ApplyPending()
        {
            Optional<TRow> pending;
            bool hasPending;
            Exception? error;
            bool loading;
            lock (Gate)
            {
                pending = _pendingValue;
                hasPending = _hasPendingValue;
                _hasPendingValue = false;
                error = _pipelineError ?? _tableError;
                loading = !_loadedLatched;
            }

            var changed = false;
            if (hasPending)
            {
                var nextHasValue = pending.HasValue;
                var nextValue = nextHasValue ? pending.Value : default;
                if (owner.HasValue != nextHasValue || (nextHasValue && !_comparer.Equals(owner.Value!, nextValue!)))
                {
                    owner.HasValue = nextHasValue;
                    owner.Value = nextValue;
                    changed = true;
                }
            }

            if (!ReferenceEquals(owner.Error, error))
            {
                owner.Error = error;
                changed = true;
            }

            if (owner.IsLoading != loading)
            {
                owner.IsLoading = loading;
                changed = true;
            }

            if (!loading || error is not null)
            {
                _loaded.TrySetResult();
            }

            return changed;
        }

        protected override void OnDisposed() => _loaded.TrySetResult();

        private void OnStreamError(Exception error)
        {
            lock (Gate)
            {
                _pipelineError = error;
            }

            Publish();
        }
    }
}
