using System.Reactive;
using System.Reactive.Disposables;
using DynamicData;

namespace LiveSet;

/// <summary>Reads a stream once: subscribes, waits until its sources have loaded, and returns the rows (<c>ToListAsync</c>).</summary>
internal sealed class LoadedRows<T, TKey>
    where T : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, T> _rows = [];
    private readonly TaskCompletionSource<T[]> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool[] _synced;
    private readonly Exception?[] _errors;
    private bool _subscribed;

    private LoadedRows(int sources)
    {
        _synced = new bool[sources];
        _errors = new Exception?[sources];
    }

    public static async Task<IReadOnlyList<T>> ReadAsync(LiveStream<T, TKey> stream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reader = new LoadedRows<T, TKey>(stream.Sources.Count);
        using (reader.Subscribe(stream))
        {
            var rows = await reader._result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return Array.AsReadOnly(stream.Order is { } order ? [.. rows.Order(order)] : rows);
        }
    }

    private CompositeDisposable Subscribe(LiveStream<T, TKey> stream)
    {
        var subscriptions = new CompositeDisposable();
        try
        {
            for (var i = 0; i < stream.Sources.Count; i++)
            {
                var index = i;
                subscriptions.Add(stream.Sources[i].IsSyncedChanged.Subscribe(Observer.Create<bool>(
                    synced => Change(() => _synced[index] = synced), Fail, SourceEnded)));
                subscriptions.Add(stream.Sources[i].ErrorChanged.Subscribe(Observer.Create<Exception?>(
                    error => Change(() => _errors[index] = error), Fail, SourceEnded)));
            }

            // Reactive sort keys are only current while the rows are subscribed to; Order is read before that ends.
            subscriptions.Add(stream.Changes.Subscribe(Observer.Create<IChangeSet<T, TKey>>(Apply, Fail)));
            Change(() => _subscribed = true);
            return subscriptions;
        }
        catch
        {
            subscriptions.Dispose();
            throw;
        }
    }

    private void Apply(IChangeSet<T, TKey> changes)
    {
        lock (_gate)
        {
            foreach (var change in changes)
            {
                if (change.Reason == ChangeReason.Remove)
                {
                    _rows.Remove(change.Key);
                }
                else if (change.Reason != ChangeReason.Moved)
                {
                    _rows[change.Key] = change.Current;
                }
            }
        }
    }

    // Tables publish their rows before they report being loaded, so once every source has, the rows are here. Not before
    // everything is subscribed to: a source that has loaded already says so before the rows are asked for.
    private void Change(Action change)
    {
        lock (_gate)
        {
            change();
            if (!_subscribed)
            {
                return;
            }

            if (Array.TrueForAll(_synced, static synced => synced))
            {
                _result.TrySetResult([.. _rows.Values]);
            }
            else if (Array.Find(_errors, static error => error is not null) is { } error)
            {
                Fail(error);
            }
        }
    }

    private void Fail(Exception error) => _result.TrySetException(error);

    private void SourceEnded() => Fail(new ObjectDisposedException(typeof(ILiveTable<,>).Name, "The table was disposed before it loaded."));
}
