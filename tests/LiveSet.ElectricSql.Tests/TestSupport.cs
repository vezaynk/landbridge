using System.Threading.Channels;
using ElectricSql;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Http;

namespace LiveSet.ElectricSql.Tests;

/// <summary>A fake Electric endpoint whose responses the test scripts one at a time, in request order.</summary>
internal sealed class ScriptedElectric : IAsyncDisposable
{
    private readonly Channel<Func<HttpContext, Task>> _responses = Channel.CreateUnbounded<Func<HttpContext, Task>>();
    private int _offset;

    private ScriptedElectric()
    {
    }

    public FakeElectric Server { get; private set; } = null!;

    public static async Task<ScriptedElectric> StartAsync()
    {
        var scripted = new ScriptedElectric();
        scripted.Server = await FakeElectric.StartAsync(async (ctx, _) =>
        {
            Func<HttpContext, Task> respond;
            try
            {
                respond = await scripted._responses.Reader.ReadAsync(ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await respond(ctx);
        });
        return scripted;
    }

    public ElectricClient CreateClient(Action<ElectricClientOptions>? configure = null) =>
        Server.CreateElectricClient(o =>
        {
            o.TypeInfoResolver = TestElectricJsonContext.Default;
            configure?.Invoke(o);
        });

    /// <summary>Queues a 200 response with these messages (JSON objects), ending with up-to-date unless told otherwise.</summary>
    public void Respond(string handle, bool upToDate, params string[] messages)
    {
        var offset = $"0_{Interlocked.Increment(ref _offset)}";
        var body = "[" + string.Join(',', upToDate ? [.. messages, FakeElectric.UpToDate] : messages) + "]";
        _responses.Writer.TryWrite(ctx => FakeElectric.WriteJsonAsync(ctx, body, handle: handle, offset: offset, cursor: offset));
    }

    public void Respond(params string[] messages) => Respond("h1", upToDate: true, messages);

    /// <summary>Queues a 409 that rotates the shape to <paramref name="newHandle"/>.</summary>
    public void Respond409(string newHandle) =>
        _responses.Writer.TryWrite(async ctx =>
        {
            ctx.Response.StatusCode = 409;
            ctx.Response.Headers["electric-handle"] = newHandle;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""[{"headers":{"control":"must-refetch"}}]""");
        });

    /// <summary>Queues a raw response.</summary>
    public void Respond(Func<HttpContext, Task> respond) => _responses.Writer.TryWrite(respond);

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}

internal static class Msg
{
    public static string Insert(string key, Guid id, string label, string status = "idle", params ulong[] txids) =>
        $$$"""{"key":"{{{key}}}","headers":{"operation":"insert"{{{TxIds(txids)}}}},"value":{"id":"{{{id}}}","label":"{{{label}}}","status":"{{{status}}}","active_count":"0"}}""";

    /// <summary>A partial update (Replica.Default): only the primary key and the changed column.</summary>
    public static string UpdateLabel(string key, Guid id, string label, params ulong[] txids) =>
        $$$"""{"key":"{{{key}}}","headers":{"operation":"update"{{{TxIds(txids)}}}},"value":{"id":"{{{id}}}","label":"{{{label}}}"}}""";

    public static string UpdateStatus(string key, Guid id, string status, params ulong[] txids) =>
        $$$"""{"key":"{{{key}}}","headers":{"operation":"update"{{{TxIds(txids)}}}},"value":{"id":"{{{id}}}","status":"{{{status}}}"}}""";

    public static string Delete(string key, Guid id, params ulong[] txids) =>
        $$$"""{"key":"{{{key}}}","headers":{"operation":"delete"{{{TxIds(txids)}}}},"value":{"id":"{{{id}}}"}}""";

    public static string SnapshotEnd(ulong xmin, ulong xmax) =>
        $$$"""{"headers":{"control":"snapshot-end","xmin":"{{{xmin}}}","xmax":"{{{xmax}}}","xip_list":[]}}""";

    private static string TxIds(ulong[] txids) => txids.Length == 0 ? "" : $",\"txids\":[{string.Join(',', txids)}]";
}

/// <summary>Records batches and applies them to a model, the way a collection would.</summary>
internal sealed class BatchRecorder<TRow, TKey> : IObserver<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private readonly object _gate = new();
    private readonly List<SyncBatch<TRow, TKey>> _batches = [];
    private readonly Dictionary<TKey, TRow> _rows = [];
    private readonly List<(Func<SyncBatch<TRow, TKey>, bool> Predicate, TaskCompletionSource<SyncBatch<TRow, TKey>> Tcs)> _waiters = [];

    /// <summary>Runs inside <see cref="OnNext"/> before the batch is recorded.</summary>
    public Action<SyncBatch<TRow, TKey>>? BeforeApply { get; init; }

    public IReadOnlyList<SyncBatch<TRow, TKey>> Batches
    {
        get
        {
            lock (_gate)
            {
                return [.. _batches];
            }
        }
    }

    public IReadOnlyDictionary<TKey, TRow> Rows
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<TKey, TRow>(_rows);
            }
        }
    }

    public Exception? Error { get; private set; }

    public bool Completed { get; private set; }

    public List<string> Violations { get; } = [];

    public void OnNext(SyncBatch<TRow, TKey> value)
    {
        BeforeApply?.Invoke(value);
        List<TaskCompletionSource<SyncBatch<TRow, TKey>>> ready = [];
        lock (_gate)
        {
            var keys = value.Upserts.Select(SelectKey).Concat(value.Deletes).ToList();
            if (keys.Count != keys.Distinct().Count())
            {
                Violations.Add($"Batch {_batches.Count} has a key more than once.");
            }

            if (value.IsReset)
            {
                _rows.Clear();
            }

            foreach (var key in value.Deletes)
            {
                _rows.Remove(key);
            }

            foreach (var row in value.Upserts)
            {
                _rows[SelectKey(row)] = row;
            }

            _batches.Add(value);
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Predicate(value))
                {
                    ready.Add(_waiters[i].Tcs);
                    _waiters.RemoveAt(i);
                }
            }
        }

        foreach (var tcs in ready)
        {
            tcs.TrySetResult(value);
        }
    }

    public void OnError(Exception error)
    {
        Error = error;
        FailWaiters(error);
    }

    public void OnCompleted()
    {
        Completed = true;
        FailWaiters(new InvalidOperationException("Completed."));
    }

    public required Func<TRow, TKey> SelectKey { get; init; }

    /// <summary>The next batch (after the ones already recorded) matching <paramref name="predicate"/>.</summary>
    public Task<SyncBatch<TRow, TKey>> NextAsync(Func<SyncBatch<TRow, TKey>, bool>? predicate = null, int timeoutMs = 5000)
    {
        var tcs = new TaskCompletionSource<SyncBatch<TRow, TKey>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _waiters.Add((predicate ?? (_ => true), tcs));
        }

        return tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    private void FailWaiters(Exception error)
    {
        List<TaskCompletionSource<SyncBatch<TRow, TKey>>> waiters;
        lock (_gate)
        {
            waiters = [.. _waiters.Select(w => w.Tcs)];
            _waiters.Clear();
        }

        foreach (var tcs in waiters)
        {
            tcs.TrySetException(error);
        }
    }
}
