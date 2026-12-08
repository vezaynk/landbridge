using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet;

/// <summary>DI entry point.</summary>
public static class LiveSetServiceCollectionExtensions
{
    /// <summary>
    /// Adds LiveSet's shared services: the collection pool (singleton), <see cref="TimeProvider"/> if missing, and a
    /// default anonymous <see cref="ILiveIdentity"/> (scoped, replaced by <c>LiveSet.Blazor</c>). Idempotent.
    /// </summary>
    public static LiveSetBuilder AddLiveSet(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        LiveSetRegistration.AddCore(services);
        return new LiveSetBuilder(services);
    }
}

/// <summary>Registers tables.</summary>
public sealed class LiveSetBuilder
{
    internal LiveSetBuilder(IServiceCollection services) => Services = services;

    /// <summary>The service collection.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Registers a table: scoped <see cref="ILiveTable{TRow, TKey}"/> (also <see cref="ILiveTableSeeding{TRow}"/>), and
    /// <see cref="ILiveCollection{TRow, TKey}"/> (fixed source) or <see cref="ILiveCollectionSource{TRow, TKey}"/>
    /// (user-dependent source) with the source's lifetime, plus the <see cref="LiveTableOptions{TRow, TKey}"/> singleton. One registration per
    /// (<typeparamref name="TRow"/>, <typeparamref name="TKey"/>). <c>configure</c> must set a source.
    /// </summary>
    public LiveSetBuilder AddTable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRow, TKey>(
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new LiveTableBuilder<TRow, TKey>(keySelector);
        builder.Options.ReadableProperties =
        [
            .. typeof(TRow)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static p => p.CanRead && p.GetIndexParameters().Length == 0),
        ];
        configure(builder);
        if (builder.Options.SourceFactory is null)
        {
            throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} has no source. Call Source(...), or a connector's Shape(...).");
        }

        LiveSetRegistration.AddTable(Services, builder.Options);
        return this;
    }
}

/// <summary>Configures one table (spec §6, §9.4). Connectors add extension methods that call <c>Source</c>.</summary>
public sealed class LiveTableBuilder<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    internal LiveTableBuilder(Func<TRow, TKey> keySelector) => Options = new LiveTableOptions<TRow, TKey>(keySelector);

    /// <summary>The options being built.</summary>
    public LiveTableOptions<TRow, TKey> Options { get; }

    /// <summary>
    /// Sets the source factory with <see cref="ServiceLifetime.Singleton"/> lifetime: it is resolved once from the root
    /// provider and its collections are pooled process-wide.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> Source(Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory) =>
        Source(factory, ServiceLifetime.Singleton);

    /// <summary>
    /// Sets the source factory with a lifetime. <see cref="ServiceLifetime.Singleton"/>: resolved once from the root
    /// provider, collections pooled process-wide (shared data such as Electric shapes).
    /// <see cref="ServiceLifetime.Scoped"/>: resolved per scope, collections pooled per scope (data that belongs to one
    /// circuit or one WebAssembly app, such as local and browser-storage sources). Transient is not supported.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> Source(Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory, ServiceLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (lifetime is not (ServiceLifetime.Singleton or ServiceLifetime.Scoped))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "A LiveSet source must be Singleton or Scoped.");
        }

        Options.SourceFactory = factory;
        Options.SourceLifetime = lifetime;
        return this;
    }

    /// <summary>Adds the optional in-memory visibility restriction (spec §4.3).</summary>
    public LiveTableBuilder<TRow, TKey> VisibleWhen(Func<ClaimsPrincipal, TRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Options.VisibleWhen = predicate;
        return this;
    }

    /// <summary>Persists inserts.</summary>
    public LiveTableBuilder<TRow, TKey> OnInsert(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnInsert = handler;
        Options.IsBuiltInLocalPersistence = false;
        return this;
    }

    /// <summary>Persists updates. Write only the fields this mutation changes.</summary>
    public LiveTableBuilder<TRow, TKey> OnUpdate(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnUpdate = handler;
        Options.IsBuiltInLocalPersistence = false;
        return this;
    }

    /// <summary>Persists deletes.</summary>
    public LiveTableBuilder<TRow, TKey> OnDelete(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnDelete = handler;
        Options.IsBuiltInLocalPersistence = false;
        return this;
    }

    /// <summary>
    /// Persists multi-mutation batches (<c>table.Batch</c> and single-table default-persisted <see cref="ILiveTransactions"/>)
    /// in a single atomic call. Required when batching more than one mutation on a table with custom persistence handlers
    /// unless a per-call <c>persist</c> callback is passed to <c>Batch</c>.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> OnBatch(Func<BatchMutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnBatch = handler;
        Options.IsBuiltInLocalPersistence = false;
        return this;
    }

    /// <summary>Row equality for resets, the handoff and <c>DistinctRecords</c> (spec §7.1). Default: <see cref="EqualityComparer{T}.Default"/>.</summary>
    public LiveTableBuilder<TRow, TKey> Comparer(IEqualityComparer<TRow> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        Options.Comparer = comparer;
        return this;
    }

    /// <summary>Fence wait timeout for <see cref="MutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>. Default 15 s.</summary>
    public LiveTableBuilder<TRow, TKey> FenceTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        Options.FenceTimeout = timeout;
        return this;
    }

    /// <summary>Enables prerender seeding (spec §8.3) with this JSON contract for rows.</summary>
    public LiveTableBuilder<TRow, TKey> Persist(JsonTypeInfo<TRow> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        Options.PersistTypeInfo = typeInfo;
        return this;
    }
}

/// <summary>A table's configuration, registered as a singleton.</summary>
public sealed class LiveTableOptions<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    internal LiveTableOptions(Func<TRow, TKey> keySelector) => KeySelector = keySelector;

    /// <summary>Extracts the key from a row.</summary>
    public Func<TRow, TKey> KeySelector { get; }

    /// <summary>Creates the source factory.</summary>
    public Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>>? SourceFactory { get; internal set; }

    /// <summary>The source's lifetime: <see cref="ServiceLifetime.Singleton"/> (default) or <see cref="ServiceLifetime.Scoped"/>.</summary>
    public ServiceLifetime SourceLifetime { get; internal set; } = ServiceLifetime.Singleton;

    /// <summary>The optional visibility predicate.</summary>
    public Func<ClaimsPrincipal, TRow, bool>? VisibleWhen { get; internal set; }

    /// <summary>
    /// Insert handler, or <see langword="null"/>. Without it (or <see cref="OnBatch"/>, or a local source), a direct
    /// <c>Insert</c> throws <see cref="LiveMissingHandlerException"/>; use a <c>persist</c> callback instead.
    /// </summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnInsert { get; internal set; }

    /// <summary>Update handler, or <see langword="null"/> (a direct <c>Update</c> then throws <see cref="LiveMissingHandlerException"/>).</summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnUpdate { get; internal set; }

    /// <summary>Delete handler, or <see langword="null"/> (a direct <c>Delete</c> then throws <see cref="LiveMissingHandlerException"/>).</summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnDelete { get; internal set; }

    /// <summary>Batch mutation handler, or <see langword="null"/> (single-mutation batches may use item handlers; multi-mutation batches require <c>OnBatch</c> or an inline <c>persist</c> callback).</summary>
    public Func<BatchMutationContext<TRow, TKey>, Task>? OnBatch { get; internal set; }

    internal bool IsBuiltInLocalPersistence { get; set; }

    internal PropertyInfo[] ReadableProperties { get; set; } = [];

    /// <summary>Row equality.</summary>
    public IEqualityComparer<TRow> Comparer { get; internal set; } = EqualityComparer<TRow>.Default;

    /// <summary>Fence timeout. Default 15 s (TanStack's default).</summary>
    public TimeSpan FenceTimeout { get; internal set; } = TimeSpan.FromSeconds(15);

    /// <summary>JSON contract for prerender seeding, or <see langword="null"/> when seeding is off.</summary>
    public JsonTypeInfo<TRow>? PersistTypeInfo { get; internal set; }
}
