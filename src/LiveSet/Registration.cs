using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Reactive.Linq;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveSet;

/// <summary>DI entry point.</summary>
public static class LiveSetServiceCollectionExtensions
{
    /// <summary>
    /// Adds LiveSet's services: the scope's gate, <see cref="TimeProvider"/> if missing, an anonymous
    /// <see cref="ILiveUser"/> (scoped, replaced by <c>LiveSet.Blazor</c>) and the scoped <see cref="ILiveContext"/> that
    /// combines that user with every <see cref="LiveSetBuilder.WithContext{T}(LiveContextKey{T}, IObservable{T})"/>. Idempotent.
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
    /// Registers a table: scoped <see cref="ILiveTable{TRow, TKey}"/> (also <see cref="ILiveTableSeeding{TRow}"/>), plus the
    /// <see cref="LiveTableOptions{TRow, TKey}"/> singleton. One unnamed registration per
    /// (<typeparamref name="TRow"/>, <typeparamref name="TKey"/>); use the named overload to register multiple tables
    /// sharing the same row and key types. <c>configure</c> must set a source.
    /// </summary>
    /// <param name="keySelector">
    /// The row's key. Written as <c>r => r.Id</c>, it also tells LiveSet which property that is, which a source needs to
    /// return just the rows of a <c>Take</c>. A key of several columns is written as <c>r => (r.A, r.B)</c>. For any other form, or a computed property that is a column, name it with
    /// <see cref="LiveTableBuilder{TRow, TKey}.KeyColumn(Expression{Func{TRow, TKey}})"/>.
    /// </param>
    /// <param name="configure">Sets the table's source and handlers.</param>
    /// <param name="keySource">Filled in by the compiler.</param>
    public LiveSetBuilder AddTable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TRow, TKey>(
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure,
        [CallerArgumentExpression(nameof(keySelector))] string? keySource = null)
        where TRow : notnull
        where TKey : notnull =>
        AddTableCore(name: null, keySelector, configure, keySource);

    /// <summary>
    /// Registers a named (keyed) table under <paramref name="name"/>: keyed scoped <see cref="ILiveTable{TRow, TKey}"/>
    /// (resolvable via <c>[FromKeyedServices]</c> or <c>GetRequiredKeyedService</c>) and keyed
    /// <see cref="LiveTableOptions{TRow, TKey}"/> singleton, allowing multiple tables to share the same
    /// (<typeparamref name="TRow"/>, <typeparamref name="TKey"/>) row contract.
    /// </summary>
    /// <param name="name">The name to register the table under.</param>
    /// <param name="keySelector"><inheritdoc cref="AddTable{TRow, TKey}(Func{TRow, TKey}, Action{LiveTableBuilder{TRow, TKey}}, string)" path="/param[@name='keySelector']"/></param>
    /// <param name="configure">Sets the table's source and handlers.</param>
    /// <param name="keySource">Filled in by the compiler.</param>
    public LiveSetBuilder AddTable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TRow, TKey>(
        string name,
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure,
        [CallerArgumentExpression(nameof(keySelector))] string? keySource = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return AddTableCore(name, keySelector, configure, keySource);
    }

    private LiveSetBuilder AddTableCore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TRow, TKey>(
        string? name,
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure,
        string? keySource)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new LiveTableBuilder<TRow, TKey>(keySelector);
        builder.Options.TableName = name;
        var allPublicProps = typeof(TRow).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        builder.Options.ReadableProperties =
        [
            .. allPublicProps.Where(static p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0),
        ];
        builder.Options.QueryProperties =
        [
            .. allPublicProps.Where(static p => p.CanRead && p.GetIndexParameters().Length == 0),
        ];
        builder.Options.DiscoveredKeyProperty = KeyPropertySource.Find(typeof(TRow), builder.Options.QueryProperties, typeof(TKey), keySource);
        builder.Options.DiscoveredKeyParts = KeyPropertySource.FindParts(typeof(TRow), builder.Options.QueryProperties, typeof(TKey), keySource);
        configure(builder);
        builder.RunAfterConfigure();
        if (builder.Options.SourceFactory is null)
        {
            var label = name is null ? typeof(TRow).Name : $"{typeof(TRow).Name} ('{name}')";
            throw new InvalidOperationException($"The LiveSet table for {label} has no source. Call a connector, such as Fetch(...), Supabase(...), Electric(...) or Local(...), or Source(...).");
        }

        if (builder.Options.IsBuiltInLocalPersistence && builder.Options.SyncMode != LiveSyncMode.Eager)
        {
            throw new InvalidOperationException($"Local tables ({typeof(TRow).Name}) keep all rows in scope and do not support {builder.Options.SyncMode} subset sync.");
        }

        LiveSetRegistration.AddTable(Services, builder.Options);
        return this;
    }

    /// <summary>
    /// Adds a per-scope context value under <paramref name="key"/> (a workspace, tenant, or locale).
    /// <paramref name="values"/> must replay its current value (<see cref="ReactiveVar{T}"/> and <c>Observable.Return</c> do).
    /// The context emits nothing until this value and every other input have emitted once.
    /// </summary>
    /// <exception cref="InvalidOperationException">A value with the same name is already registered.</exception>
    public LiveSetBuilder WithContext<T>(LiveContextKey<T> key, IObservable<T> values)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(values);
        return WithContext(key, _ => values);
    }

    /// <inheritdoc cref="WithContext{T}(LiveContextKey{T}, IObservable{T})"/>
    public LiveSetBuilder WithContext<T>(LiveContextKey<T> key, Func<IServiceProvider, IObservable<T>> values)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(values);
        foreach (var descriptor in Services)
        {
            if (descriptor.ImplementationInstance is LiveContextBinding existing
                && string.Equals(existing.Name, key.Name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"A LiveSet context value named '{key.Name}' is already registered.");
            }
        }

        Services.AddSingleton(new LiveContextBinding(key.Name, services =>
        {
            var observable = values(services) ?? throw new InvalidOperationException($"The LiveSet context value '{key.Name}' has no observable.");
            return observable.Select(value => (object)value);
        }));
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

    private List<Action<LiveTableBuilder<TRow, TKey>>>? _afterConfigure;

    /// <summary>
    /// Sets the source factory. It is resolved per scope, and the table owns the sources it creates: each Blazor Server
    /// circuit, WebAssembly app or test scope holds its own rows. A source may share work between scopes itself (the
    /// Electric client shares one stream per shape).
    /// </summary>
    /// <exception cref="InvalidOperationException">The table already has a source: connectors call this too.</exception>
    public LiveTableBuilder<TRow, TKey> Source(Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Options.SourceFactory is not null)
        {
            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} already has a source. A table reads from one place: call one connector (Fetch, Supabase, Electric, Local, ...) or Source(...), once.");
        }

        Options.SourceFactory = factory;
        return this;
    }

    /// <summary>
    /// Adds the optional in-memory visibility restriction (spec §4.3). Defence in depth only: it filters rows already on
    /// the client, including optimistic ones. The source's partition is the access control.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> VisibleWhen(Func<LiveContext, TRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Options.VisibleWhen = predicate;
        return this;
    }

    /// <summary>
    /// Everyone shares the table's rows, and they are read once, without a user: an anonymous pull for <c>Fetch</c>, no
    /// token for <c>Postgrest</c>, the API key alone for <c>Supabase</c>. A <c>Local()</c> table's rows are kept once for the
    /// whole server, and anyone can change them too. Only for rows that anyone may read.
    /// </summary>
    /// <remarks>
    /// Not for Electric tables, which share by shape already, nor for ones kept in the browser. A custom connector reads
    /// <see cref="LiveTableOptions{TRow, TKey}.IsPublic"/>.
    /// </remarks>
    public LiveTableBuilder<TRow, TKey> Public()
    {
        Options.IsPublic = true;
        return this;
    }

    /// <summary>Persists inserts.</summary>
    public LiveTableBuilder<TRow, TKey> OnInsert(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnInsert = handler;
        return this;
    }

    /// <summary>
    /// <inheritdoc cref="OnInsert(Func{MutationContext{TRow, TKey}, Task})" path="/summary"/> The transaction id the handler returns is
    /// waited for, as with <see cref="MutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>; <see langword="null"/> means there is
    /// nothing to wait for.
    /// </summary>
    [OverloadResolutionPriority(1)] // A handler that only throws fits both overloads that return an id.
    public LiveTableBuilder<TRow, TKey> OnInsert(Func<MutationContext<TRow, TKey>, Task<ulong?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnInsert(async Task (ctx) =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        });
    }

    /// <inheritdoc cref="OnInsert(Func{MutationContext{TRow, TKey}, Task{ulong?}})"/>
    public LiveTableBuilder<TRow, TKey> OnInsert(Func<MutationContext<TRow, TKey>, Task<ulong>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnInsert(async Task (ctx) => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false));
    }

    /// <summary>
    /// Persists upserts: saves the row whether or not one with its key exists, in one statement such as
    /// <c>INSERT ... ON CONFLICT ... DO UPDATE</c>.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> OnUpsert(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnUpsert = handler;
        return this;
    }

    /// <summary>
    /// <inheritdoc cref="OnUpsert(Func{MutationContext{TRow, TKey}, Task})" path="/summary"/> The transaction id the handler returns is
    /// waited for, as with <see cref="MutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>; <see langword="null"/> means there is
    /// nothing to wait for.
    /// </summary>
    [OverloadResolutionPriority(1)] // A handler that only throws fits both overloads that return an id.
    public LiveTableBuilder<TRow, TKey> OnUpsert(Func<MutationContext<TRow, TKey>, Task<ulong?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnUpsert(async Task (ctx) =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        });
    }

    /// <inheritdoc cref="OnUpsert(Func{MutationContext{TRow, TKey}, Task{ulong?}})"/>
    public LiveTableBuilder<TRow, TKey> OnUpsert(Func<MutationContext<TRow, TKey>, Task<ulong>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnUpsert(async Task (ctx) => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false));
    }

    /// <summary>Persists updates. Write only the fields this mutation changes.</summary>
    public LiveTableBuilder<TRow, TKey> OnUpdate(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnUpdate = handler;
        return this;
    }

    /// <summary>
    /// <inheritdoc cref="OnUpdate(Func{MutationContext{TRow, TKey}, Task})" path="/summary"/> The transaction id the handler returns is
    /// waited for, as with <see cref="MutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>; <see langword="null"/> means there is
    /// nothing to wait for.
    /// </summary>
    [OverloadResolutionPriority(1)] // A handler that only throws fits both overloads that return an id.
    public LiveTableBuilder<TRow, TKey> OnUpdate(Func<MutationContext<TRow, TKey>, Task<ulong?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnUpdate(async Task (ctx) =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        });
    }

    /// <inheritdoc cref="OnUpdate(Func{MutationContext{TRow, TKey}, Task{ulong?}})"/>
    public LiveTableBuilder<TRow, TKey> OnUpdate(Func<MutationContext<TRow, TKey>, Task<ulong>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnUpdate(async Task (ctx) => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false));
    }

    /// <summary>Persists deletes.</summary>
    public LiveTableBuilder<TRow, TKey> OnDelete(Func<MutationContext<TRow, TKey>, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options.OnDelete = handler;
        return this;
    }

    /// <summary>
    /// <inheritdoc cref="OnDelete(Func{MutationContext{TRow, TKey}, Task})" path="/summary"/> The transaction id the handler returns is
    /// waited for, as with <see cref="MutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>; <see langword="null"/> means there is
    /// nothing to wait for.
    /// </summary>
    [OverloadResolutionPriority(1)] // A handler that only throws fits both overloads that return an id.
    public LiveTableBuilder<TRow, TKey> OnDelete(Func<MutationContext<TRow, TKey>, Task<ulong?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnDelete(async Task (ctx) =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        });
    }

    /// <inheritdoc cref="OnDelete(Func{MutationContext{TRow, TKey}, Task{ulong?}})"/>
    public LiveTableBuilder<TRow, TKey> OnDelete(Func<MutationContext<TRow, TKey>, Task<ulong>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnDelete(async Task (ctx) => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false));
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
        return this;
    }

    /// <summary>
    /// <inheritdoc cref="OnBatch(Func{BatchMutationContext{TRow, TKey}, Task})" path="/summary"/> The transaction id the handler returns is
    /// waited for, as with <see cref="BatchMutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>; <see langword="null"/> means there is
    /// nothing to wait for.
    /// </summary>
    [OverloadResolutionPriority(1)] // A handler that only throws fits both overloads that return an id.
    public LiveTableBuilder<TRow, TKey> OnBatch(Func<BatchMutationContext<TRow, TKey>, Task<ulong?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnBatch(async Task (ctx) =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        });
    }

    /// <inheritdoc cref="OnBatch(Func{BatchMutationContext{TRow, TKey}, Task{ulong?}})"/>
    public LiveTableBuilder<TRow, TKey> OnBatch(Func<BatchMutationContext<TRow, TKey>, Task<ulong>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnBatch(async Task (ctx) => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false));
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

    /// <summary>
    /// Runs <paramref name="callback"/> after the caller's <c>AddTable</c> configuration returns, so a connector can
    /// wrap handlers the caller sets later in that same callback.
    /// </summary>
    internal LiveTableBuilder<TRow, TKey> AfterConfigure(Action<LiveTableBuilder<TRow, TKey>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        (_afterConfigure ??= []).Add(callback);
        return this;
    }

    /// <summary>Runs <see cref="AfterConfigure"/> callbacks. Called once, after the table configuration callback.</summary>
    internal void RunAfterConfigure()
    {
        if (_afterConfigure is null)
        {
            return;
        }

        foreach (var callback in _afterConfigure)
        {
            callback(this);
        }
    }

    /// <summary>
    /// Lets a Blazor component carry the table's prerendered rows over to the interactive page (spec §8.3). The component opts in with its own <c>PrerenderSeed(table)</c>. It saves nothing else: to keep
    /// rows in the browser or in memory, use <c>BrowserStorage</c> or <c>Local</c>.
    /// </summary>
    /// <param name="typeInfo">
    /// How the rows are written. Leave it out if the table has a JSON contract already, from its connector or
    /// <see cref="JsonContract"/>.
    /// </param>
    public LiveTableBuilder<TRow, TKey> PrerenderSeed(JsonTypeInfo<TRow>? typeInfo = null)
    {
        if (typeInfo is null)
        {
            return AfterConfigure(static configured => configured.Options.PersistTypeInfo ??= configured.Options.RowTypeInfo
                ?? throw new InvalidOperationException(
                    $"PrerenderSeed() on the LiveSet table for {typeof(TRow).Name} needs the row's JSON contract, and the table has none. Pass it: PrerenderSeed(AppJson.Default.{typeof(TRow).Name})."));
        }

        Options.PersistTypeInfo = typeInfo;
        Options.RowTypeInfo ??= typeInfo;
        return this;
    }

    /// <summary>
    /// Supplies the <see cref="JsonTypeInfo{T}"/> contract used to resolve property names for query-driven subset pushdown
    /// without enabling prerender seeding.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> JsonContract(JsonTypeInfo<TRow> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        Options.RowTypeInfo = typeInfo;
        return this;
    }

    /// <summary>
    /// Maps <paramref name="property"/> to an explicit application/connector column name for query-driven subset pushdown.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> Column<TProp>(Expression<Func<TRow, TProp>> property, string columnName)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        var body = LiveColumnResolver<TRow>.StripConvert(property.Body);
        if (body is not MemberExpression { Member: PropertyInfo prop, Expression: { } target }
            || LiveColumnResolver<TRow>.StripConvert(target) != property.Parameters[0])
        {
            throw new ArgumentException("Column mapping selector must access a direct public property of the row.", nameof(property));
        }

        (Options.ColumnMappings ??= new Dictionary<string, string>(StringComparer.Ordinal))[prop.Name] = columnName;
        return this;
    }

    /// <summary>
    /// Identifies the primary-key property on <typeparamref name="TRow"/> used for deterministic tie-breaking when pushing
    /// <c>Take</c>/<c>Skip</c> slices to a subset loader. Only needed when the table's key selector isn't written as
    /// <c>r => r.Id</c>.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> KeyColumn(Expression<Func<TRow, TKey>> keyProperty)
    {
        ArgumentNullException.ThrowIfNull(keyProperty);
        var body = LiveColumnResolver<TRow>.StripConvert(keyProperty.Body);
        if (body is not MemberExpression { Member: PropertyInfo prop, Expression: { } target }
            || LiveColumnResolver<TRow>.StripConvert(target) != keyProperty.Parameters[0])
        {
            throw new ArgumentException("Key column selector must access a direct public property of the row.", nameof(keyProperty));
        }

        Options.ExplicitKeyProperty = prop;
        Options.ExplicitKeyColumn = null;
        return this;
    }

    /// <summary>
    /// Sets an explicit connector column name for the table's primary key when pushing <c>Take</c>/<c>Skip</c> slices
    /// to a subset loader. Ignored when <typeparamref name="TKey"/>'s ordering depends on database collation (such as <see cref="string"/>)
    /// unless <see cref="LiveSubsetOptions.TrustSourceOrdering"/> is enabled.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> KeyColumn(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        Options.ExplicitKeyColumn = columnName;
        Options.ExplicitKeyProperty = null;
        return this;
    }

    /// <summary>
    /// Registers a dynamic column accessor used by <see cref="LiveSubset"/> in-memory filtering and ordering when a
    /// column name does not match a compiled C# property on <typeparamref name="TRow"/> (for example, runtime-defined
    /// dictionary fields on a dynamic entity record). Returning <c>Found: false</c> broadens conservatively; returning
    /// <c>Found: true</c> with <c>Value: null</c> evaluates 3-valued SQL <c>NULL</c> semantics.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> DynamicColumns(Func<TRow, string, (bool Found, object? Value)> accessor)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        Options.DynamicColumnGetter = accessor;
        return this;
    }

    /// <summary>
    /// Registers a dictionary-backed dynamic column accessor used by <see cref="LiveSubset"/> in-memory filtering and
    /// ordering when a column name does not match a compiled C# property on <typeparamref name="TRow"/>. Absent keys in a
    /// non-null dictionary evaluate as <see langword="null"/>.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> DynamicColumns<TValue>(Func<TRow, IReadOnlyDictionary<string, TValue>?> dictionarySelector)
    {
        ArgumentNullException.ThrowIfNull(dictionarySelector);
        Options.DynamicColumnGetter = (row, column) =>
        {
            var dict = dictionarySelector(row);
            if (dict is null)
            {
                return (true, null);
            }

            return dict.TryGetValue(column, out var val) ? (true, val) : (true, null);
        };
        return this;
    }

    /// <summary>
    /// Configures query-driven on-demand sync (<see cref="LiveSyncMode.OnDemand"/>): the table starts empty, requests only
    /// the subsets needed by active queries, and evicts unreferenced rows when queries are disposed.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> OnDemand(Action<LiveSubsetOptions>? configure = null)
    {
        Options.SyncMode = LiveSyncMode.OnDemand;
        configure?.Invoke(Options.SubsetOptions);
        return this;
    }

    /// <summary>
    /// Configures progressive sync (<see cref="LiveSyncMode.Progressive"/>): active queries load their subsets immediately
    /// for a fast first paint while the full source syncs in the background, then transitions seamlessly to eager mode.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> Progressive(Action<LiveSubsetOptions>? configure = null)
    {
        Options.SyncMode = LiveSyncMode.Progressive;
        configure?.Invoke(Options.SubsetOptions);
        return this;
    }

    /// <summary>
    /// Registers an expression-backed equality index on <paramref name="selector"/> so standard <c>Where</c> predicates
    /// (including reactive <see cref="ReactiveVar{T}"/> and <see cref="IObservable{T}"/> parameters) and <see cref="LiveSubset"/>
    /// queries automatically route equality and <c>IN</c> lookups on that property through a shared <c>O(1)</c> in-memory
    /// index on <see cref="LiveSyncMode.Eager"/> and synced <see cref="LiveSyncMode.Progressive"/> tables.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TValue>(Expression<Func<TRow, TValue>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return AddIndex(LiveIndex.By(selector));
    }

    /// <summary>
    /// Registers an expression-backed <see cref="LiveIndex{TRow, TValue}"/> (created with
    /// <see cref="LiveIndex.By{TRow, TValue}(Expression{Func{TRow, TValue}})"/>) on this table so standard <c>Where</c>
    /// equality predicates and <c>table.Where(index.Is(...))</c> share the exact same <c>O(1)</c> index buckets.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TValue>(LiveIndex<TRow, TValue> index)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (index.Expression is not { } selector)
        {
            throw new ArgumentException(
                "Table-registered indexes require an expression-backed LiveIndex created with LiveIndex.By(row => row.Property) or builder.AddIndex(row => row.Property).",
                nameof(index));
        }

        var prop = ExtractDirectProperty(selector, nameof(index));
        var registered = new RegisteredTableIndex<TRow, TKey, TValue>(prop, index);
        var list = Options.RegisteredIndexes ??= [];
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Property.Name, prop.Name, StringComparison.Ordinal)
                && list[i] is RegisteredTableIndex<TRow, TKey, TValue>)
            {
                list[i] = registered;
                return this;
            }
        }

        list.Add(registered);
        return this;
    }

    /// <summary>
    /// Registers a client-side secondary index on <paramref name="selector"/> using the specified typed
    /// <paramref name="indexer"/> (such as <see cref="LiveIndexer.Ordered{TValue}(LiveIndexField{TValue})"/>,
    /// <see cref="LiveIndexer.Hash{TValue}(IEqualityComparer{TValue})"/>, <see cref="LiveIndexer.Prefix()"/>,
    /// <see cref="LiveIndexer.Trigram()"/>, or a custom <see cref="ILiveIndexer{TValue}"/> implementation).
    /// Multiple distinct indexers may be registered on the same property.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TValue>(
        Expression<Func<TRow, TValue>> selector,
        ILiveIndexer<TValue> indexer)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(indexer);

        // Default uncustomized LiveIndexer.Hash<TValue>() shares LiveIndexHost directly:
        if (ReferenceEquals(indexer, HashLiveIndexer<TValue>.Default))
        {
            return AddIndex(LiveIndex.By(selector));
        }

        var prop = ExtractDirectProperty(selector, nameof(selector));
        var compiled = selector.Compile();
        var addedAny = false;

        if (indexer is IMultiValueRegisteredIndexFactory<TValue> mvFactory)
        {
            RegisterOrReplaceCapability(mvFactory.CreateRegistered<TRow, TKey>(prop, compiled));
            addedAny = true;
        }

        if (indexer is ILiveRangeIndexer<TValue> rangeIndexer)
        {
            RegisterOrReplaceCapability(new RegisteredRangeTableIndex<TRow, TKey, TValue>(prop, compiled, rangeIndexer));
            addedAny = true;
        }

        if (indexer is ILiveEqualityIndexer<TValue> eqIndexer)
        {
            RegisterOrReplaceCapability(new RegisteredEqualityTableIndex<TRow, TKey, TValue>(prop, compiled, eqIndexer));
            addedAny = true;
        }

        if (typeof(TValue) == typeof(string) && indexer is ILiveTextIndexer textIndexer)
        {
            var stringSelector = (Func<TRow, string?>)(object)compiled;
            RegisterOrReplaceCapability(new RegisteredTextTableIndex<TRow, TKey>(prop, stringSelector, textIndexer));
            addedAny = true;
        }

        if (!addedAny)
        {
            throw new ArgumentException(
                $"Indexer '{indexer.GetType().Name}' must implement at least one typed capability interface (ILiveEqualityIndexer<T>, ILiveRangeIndexer<T>, ILiveMultiValueIndexer<TCollection, TElement>, or ILiveTextIndexer).",
                nameof(indexer));
        }

        return this;
    }

    /// <summary>
    /// Registers a client-side secondary index on <paramref name="selector"/> using a zero-argument
    /// <paramref name="indexerFactory"/> (for example <c>t.AddIndex(r =&gt; r.Title, LiveIndexer.Trigram)</c>).
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TValue>(
        Expression<Func<TRow, TValue>> selector,
        Func<ILiveIndexer<TValue>> indexerFactory)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(indexerFactory);
        var indexer = indexerFactory() ?? throw new ArgumentException("Indexer factory returned null.", nameof(indexerFactory));
        return AddIndex(selector, indexer);
    }

    /// <summary>
    /// Registers a client-side secondary index on <paramref name="selector"/> using a generic method-group factory
    /// (for example <c>t.AddIndex(r =&gt; r.CreatedAt, LiveIndexer.Ordered)</c>).
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TValue>(
        Expression<Func<TRow, TValue>> selector,
        Func<LiveIndexField<TValue>, ILiveIndexer<TValue>> indexerFactory)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(indexerFactory);
        var indexer = indexerFactory(default) ?? throw new ArgumentException("Indexer factory returned null.", nameof(indexerFactory));
        return AddIndex(selector, indexer);
    }

    /// <summary>
    /// Registers an inverted multi-value collection index on <paramref name="selector"/> (such as
    /// <c>t.AddIndex(r =&gt; r.Tags, LiveIndexer.Elements&lt;string&gt;())</c> or a custom
    /// <see cref="ILiveMultiValueIndexer{TCollection, TElement}"/>) so <c>row.Tags.Contains(value)</c> predicates
    /// execute in <c>O(1)</c>.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TCollection, TElement>(
        Expression<Func<TRow, TCollection>> selector,
        ILiveMultiValueIndexer<TCollection, TElement> indexer)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(indexer);
        var prop = ExtractDirectProperty(selector, nameof(selector));
        var compiled = selector.Compile();
        RegisterOrReplaceCapability(new RegisteredMultiValueTableIndex<TRow, TKey, TCollection, TElement>(prop, compiled, indexer));
        return this;
    }

    /// <summary>
    /// Registers an inverted multi-value collection index on <paramref name="selector"/> using a factory delegate.
    /// </summary>
    public LiveTableBuilder<TRow, TKey> AddIndex<TCollection, TElement>(
        Expression<Func<TRow, TCollection>> selector,
        Func<ILiveMultiValueIndexer<TCollection, TElement>> indexerFactory)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(indexerFactory);
        var indexer = indexerFactory() ?? throw new ArgumentException("Indexer factory returned null.", nameof(indexerFactory));
        return AddIndex(selector, indexer);
    }

    private static PropertyInfo ExtractDirectProperty<TValue>(Expression<Func<TRow, TValue>> selector, string paramName)
    {
        var body = LiveColumnResolver<TRow>.StripConvert(selector.Body);
        if (body is not MemberExpression { Member: PropertyInfo prop, Expression: { } target }
            || LiveColumnResolver<TRow>.StripConvert(target) != selector.Parameters[0])
        {
            throw new ArgumentException("Index selector must access a direct public property of the row.", paramName);
        }

        return prop;
    }

    private void RegisterOrReplaceCapability(IRegisteredTableIndex<TRow, TKey> registered)
    {
        var list = Options.RegisteredIndexes ??= [];
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Property.Name, registered.Property.Name, StringComparison.Ordinal)
                && list[i].GetType() == registered.GetType()
                && ReferenceEquals(list[i].IndexInstance, registered.IndexInstance))
            {
                list[i] = registered;
                return;
            }
        }

        list.Add(registered);
    }
}

/// <summary>A table's configuration, registered as a singleton.</summary>
public sealed class LiveTableOptions<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private LiveColumnResolver<TRow>? _columnResolver;

    internal LiveTableOptions(Func<TRow, TKey> keySelector) => KeySelector = keySelector;

    /// <summary>Optional keyed service name when registered via <see cref="LiveSetBuilder.AddTable{TRow, TKey}(string, Func{TRow, TKey}, Action{LiveTableBuilder{TRow, TKey}}, string)"/>.</summary>
    public string? TableName { get; internal set; }

    /// <summary>Extracts the key from a row.</summary>
    public Func<TRow, TKey> KeySelector { get; }

    /// <summary>Creates the source factory.</summary>
    public Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>>? SourceFactory { get; internal set; }

    /// <summary>The optional visibility predicate.</summary>
    public Func<LiveContext, TRow, bool>? VisibleWhen { get; internal set; }

    /// <summary>
    /// Insert handler, or <see langword="null"/>. Without it (or a self-persisting local source), a direct
    /// <c>Insert</c> throws <see cref="LiveMissingHandlerException"/>; <see cref="OnBatch"/> satisfies <c>table.Batch(...)</c>
    /// and <c>ILiveTransactions.Execute(..., persist: null)</c>, or pass an explicit <c>persist</c> callback.
    /// </summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnInsert { get; internal set; }

    /// <summary>Upsert handler, or <see langword="null"/> (a direct <c>Upsert</c> then throws <see cref="LiveMissingHandlerException"/>).</summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnUpsert { get; internal set; }

    /// <summary>Update handler, or <see langword="null"/> (a direct <c>Update</c> then throws <see cref="LiveMissingHandlerException"/>).</summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnUpdate { get; internal set; }

    /// <summary>Delete handler, or <see langword="null"/> (a direct <c>Delete</c> then throws <see cref="LiveMissingHandlerException"/>).</summary>
    public Func<MutationContext<TRow, TKey>, Task>? OnDelete { get; internal set; }

    /// <summary>Batch mutation handler, or <see langword="null"/> (single-mutation batches may use item handlers; multi-mutation batches require <c>OnBatch</c> or an inline <c>persist</c> callback).</summary>
    public Func<BatchMutationContext<TRow, TKey>, Task>? OnBatch { get; internal set; }

    internal bool IsBuiltInLocalPersistence { get; set; }

    /// <summary>Whether everyone shares the table's rows (<see cref="LiveTableBuilder{TRow, TKey}.Public"/>).</summary>
    public bool IsPublic { get; internal set; }

    internal PropertyInfo[] ReadableProperties { get; set; } = [];

    internal PropertyInfo[] QueryProperties { get; set; } = [];

    /// <summary>
    /// Whether two rows are the same in every property. The comparer alone doesn't tell: it may leave out a version, and
    /// the next save needs the server's.
    /// </summary>
    internal bool IsCopy(TRow a, TRow b)
    {
        try
        {
            return QueryProperties.Length > 0
                && a.GetType() == b.GetType()
                && Comparer.Equals(a, b)
                && Array.TrueForAll(QueryProperties, p => HasSameContent(p.GetValue(a), p.GetValue(b)));
        }
        catch (Exception)
        {
            // A getter or comparer that throws.
            return false;
        }
    }

    /// <summary>Deeper than any row's collections. One that contains itself would never end.</summary>
    private const int MaxCollectionDepth = 16;

    // Two lists with the same values don't equal each other.
    private static bool HasSameContent(object? a, object? b, int depth = 0)
    {
        if (Equals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.GetType() != b.GetType() || depth == MaxCollectionDepth)
        {
            return false;
        }

        // Equal sets and dictionaries can list what they hold in different orders.
        if (IsHashSet(a.GetType()))
        {
            return HoldSameItems(((IEnumerable)a).Cast<object?>(), ((IEnumerable)b).Cast<object?>(), depth + 1);
        }

        if (a is not ICollection x || b is not ICollection y || x.Count != y.Count)
        {
            return false;
        }

        if (a is IDictionary left && b is IDictionary right)
        {
            foreach (DictionaryEntry entry in left)
            {
                if (!right.Contains(entry.Key) || !HasSameContent(entry.Value, right[entry.Key], depth + 1))
                {
                    return false;
                }
            }

            // The two may compare keys differently.
            return right.Keys.Cast<object>().All(left.Contains);
        }

        var other = y.GetEnumerator();
        foreach (var item in x)
        {
            if (!other.MoveNext() || !HasSameContent(item, other.Current, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether each item of one set has its own match in the other. A set's comparer may tell equal items apart, so they are
    /// counted, and lists in a set are equal by their values.
    /// </summary>
    private static bool HoldSameItems(IEnumerable<object?> a, IEnumerable<object?> b, int depth)
    {
        List<object?> left = [.. a], right = [.. b];
        if (left.Count != right.Count)
        {
            return false;
        }

        var counts = new Dictionary<ValueTuple<object?>, int>();
        foreach (var item in right)
        {
            counts[new(item)] = counts.GetValueOrDefault(new(item)) + 1;
        }

        var unmatched = left.Where(item => !TryTake(item)).ToList();
        if (unmatched.Count == 0)
        {
            return true;
        }

        var rest = right.Where(TryTake).ToList();
        return unmatched.TrueForAll(item =>
        {
            var match = rest.FindIndex(other => HasSameContent(item, other, depth));
            if (match >= 0)
            {
                rest.RemoveAt(match);
            }

            return match >= 0;
        });

        bool TryTake(object? item)
        {
            if (counts.GetValueOrDefault(new(item)) is not (> 0 and var count))
            {
                return false;
            }

            counts[new(item)] = count - 1;
            return true;
        }
    }

    private static bool IsHashSet(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() is var definition
        && (definition == typeof(HashSet<>) || definition == typeof(ImmutableHashSet<>));

    internal PropertyInfo? DiscoveredKeyProperty { get; set; }

    /// <summary>The properties of a key of several columns.</summary>
    internal PropertyInfo[] DiscoveredKeyParts { get; set; } = [];

    internal PropertyInfo? ExplicitKeyProperty { get; set; }

    internal string? ExplicitKeyColumn { get; set; }

    internal Dictionary<string, string>? ColumnMappings { get; set; }

    internal Func<TRow, string, (bool Found, object? Value)>? DynamicColumnGetter { get; set; }

    internal List<IRegisteredTableIndex<TRow, TKey>>? RegisteredIndexes { get; set; }

    /// <summary>Row equality.</summary>
    public IEqualityComparer<TRow> Comparer { get; internal set; } = EqualityComparer<TRow>.Default;

    /// <summary>Fence timeout. Default 15 s (TanStack's default).</summary>
    public TimeSpan FenceTimeout { get; internal set; } = TimeSpan.FromSeconds(15);

    /// <summary>JSON contract for prerender seeding, or <see langword="null"/> when seeding is off.</summary>
    public JsonTypeInfo<TRow>? PersistTypeInfo { get; internal set; }

    /// <summary>JSON contract used for column-name resolution, or <see langword="null"/>.</summary>
    public JsonTypeInfo<TRow>? RowTypeInfo { get; internal set; }

    /// <summary>How the table syncs rows from its source (<see cref="LiveSyncMode.Eager"/> by default).</summary>
    public LiveSyncMode SyncMode { get; internal set; } = LiveSyncMode.Eager;

    /// <summary>Translation and strictness options for query-driven subset pushdown.</summary>
    public LiveSubsetOptions SubsetOptions { get; } = new();

    private const int MaxReportedFragments = 256;
    private readonly HashSet<string> _reportedFragments = new(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="SubsetOptions"/>, reporting to <paramref name="log"/> when the app neither set
    /// <see cref="LiveSubsetOptions.OnUntranslated"/> nor chose <see cref="LiveSubsetOptions.Strict"/>: each fragment once
    /// for the app's lifetime, however many scopes and renders run the query.
    /// </summary>
    internal LiveSubsetOptions GetReportingSubsetOptions(ILogger log, string table)
    {
        var options = SubsetOptions;
        if (SyncMode == LiveSyncMode.Eager || options.Strict || options.OnUntranslated is not null || !log.IsEnabled(LogLevel.Warning))
        {
            return options;
        }

        return new LiveSubsetOptions
        {
            TrustSourceOrdering = options.TrustSourceOrdering,
            OnUntranslated = fragment =>
            {
                var text = fragment.Expression.ToString();
                lock (_reportedFragments)
                {
                    if (_reportedFragments.Count >= MaxReportedFragments || !_reportedFragments.Add(text))
                    {
                        return;
                    }
                }

                LiveSetLog.FilterNotPushedDown(log, table, text, fragment.Reason);
            },
        };
    }

    internal LiveColumnResolver<TRow> GetColumnResolver(JsonTypeInfo<TRow>? fallbackTypeInfo = null)
    {
        var effectiveTypeInfo = RowTypeInfo ?? PersistTypeInfo ?? fallbackTypeInfo;
        if (fallbackTypeInfo is null || effectiveTypeInfo == (RowTypeInfo ?? PersistTypeInfo))
        {
            return _columnResolver ??= CreateColumnResolver(effectiveTypeInfo);
        }

        return CreateColumnResolver(effectiveTypeInfo);
    }

    private LiveColumnResolver<TRow> CreateColumnResolver(JsonTypeInfo<TRow>? typeInfo)
    {
        var resolver = new LiveColumnResolver<TRow>(QueryProperties, ColumnMappings, typeInfo, DynamicColumnGetter);
        resolver.EqualityKeyColumns = EqualityKeyColumnsFor(resolver);
        return resolver;
    }

    /// <summary>The key's columns if the source orders them as .NET orders the keys, and none otherwise.</summary>
    internal IReadOnlyList<string> GetKeyColumns(JsonTypeInfo<TRow>? fallbackTypeInfo = null)
    {
        var columns = GetEqualityKeyColumns(fallbackTypeInfo);
        IEnumerable<Type> types = columns.Count > 1 ? DiscoveredKeyParts.Select(static p => p.PropertyType) : [typeof(TKey)];
        return types.All(t => LiveSubsetTranslator.IsPushableOrderType(t, SubsetOptions.TrustSourceOrdering)) ? columns : [];
    }

    internal IReadOnlyList<string> GetEqualityKeyColumns(JsonTypeInfo<TRow>? fallbackTypeInfo = null) =>
        GetColumnResolver(fallbackTypeInfo).EqualityKeyColumns;

    private string[] EqualityKeyColumnsFor(LiveColumnResolver<TRow> resolver)
    {
        if (KeyPropertySource.IsFloatingPoint(typeof(TKey)))
        {
            return [];
        }

        if (ExplicitKeyColumn is not null)
        {
            return [ExplicitKeyColumn];
        }

        if ((ExplicitKeyProperty ?? DiscoveredKeyProperty) is { } keyProp)
        {
            return [resolver.ResolveProperty(keyProp)];
        }

        return Array.Exists(DiscoveredKeyParts, static p => KeyPropertySource.IsFloatingPoint(p.PropertyType))
            ? []
            : [.. DiscoveredKeyParts.Select(resolver.ResolveProperty)];
    }
}
