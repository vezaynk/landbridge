using System.Collections.Concurrent;
using System.Security.Claims;

namespace LiveSet.Testing;

/// <summary>
/// An <see cref="ILiveSourceFactory{TRow, TKey}"/> over <see cref="InMemoryLiveSync{TRow, TKey}"/>s keyed by an arbitrary
/// string, so tests can exercise the pool and identity switches without a real backend (spec §5). The sync for a key
/// persists across creates; tests prepare data through <see cref="this[string]"/> before or after the pool connects.
/// </summary>
public sealed class InMemoryLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>The key a fixed source resolves to.</summary>
    public const string DefaultKey = "default";

    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<ClaimsPrincipal, string>? _keyForUser;
    private readonly TimeProvider? _time;
    private readonly ConcurrentDictionary<string, InMemoryLiveSync<TRow, TKey>> _syncs = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Key, LiveSeed<TRow>? Seed)> _creates = new();

    /// <summary>
    /// Creates the factory. With <paramref name="keyForUser"/> the source is user-dependent and each user reads the key
    /// it returns; without it every scope reads <see cref="DefaultKey"/>.
    /// </summary>
    public InMemoryLiveSource(Func<TRow, TKey> keySelector, Func<ClaimsPrincipal, string>? keyForUser = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        _keySelector = keySelector;
        _keyForUser = keyForUser;
        _time = timeProvider;
    }

    /// <inheritdoc />
    public bool IsUserDependent => _keyForUser is not null;

    /// <summary>The sync for <paramref name="key"/>, created on first access.</summary>
    public InMemoryLiveSync<TRow, TKey> this[string key] => _syncs.GetOrAdd(key, _ => new InMemoryLiveSync<TRow, TKey>(_keySelector, _time));

    /// <summary>The sync for <see cref="DefaultKey"/>.</summary>
    public InMemoryLiveSync<TRow, TKey> Default => this[DefaultKey];

    /// <summary>Every <see cref="Create"/> call, in order, with the seed it was given.</summary>
    public IReadOnlyList<(string Key, LiveSeed<TRow>? Seed)> Creates => [.. _creates];

    /// <inheritdoc />
    public LiveSourceRef Resolve(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new LiveSourceRef(_keyForUser?.Invoke(user) ?? DefaultKey);
    }

    /// <inheritdoc />
    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        _creates.Enqueue((source.Key, seed));
        var sync = this[source.Key];
        return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
    }
}

/// <summary>Registration helpers for in-memory sources.</summary>
public static class InMemoryLiveSourceExtensions
{
    /// <summary>Uses <paramref name="source"/> as the table's source.</summary>
    public static LiveTableBuilder<TRow, TKey> InMemory<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, InMemoryLiveSource<TRow, TKey> source)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);
        return builder.Source(_ => source);
    }
}
