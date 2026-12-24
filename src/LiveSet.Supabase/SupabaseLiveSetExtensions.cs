using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using DynamicData.Kernel;
using LiveSet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet.Supabase;

/// <summary>Registers Supabase-backed LiveSet tables.</summary>
public static class SupabaseLiveSetExtensions
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> used for PostgREST, to configure it (a timeout, a proxy, resilience):
    /// <c>services.AddHttpClient(SupabaseLiveSetExtensions.HttpClientName)</c>.
    /// </summary>
    public const string HttpClientName = "LiveSet.Supabase";

    /// <summary>Sets the Supabase project for the app's <c>.Supabase(...)</c> tables.</summary>
    /// <example><code>
    /// services.AddLiveSet()
    ///     .AddSupabase(o =&gt;
    ///     {
    ///         o.Url = new Uri("https://abc.supabase.co");
    ///         o.ApiKey = "sb_publishable_...";
    ///         o.AccessToken = (sp, ct) =&gt; sp.GetRequiredService&lt;MySession&gt;().GetAccessTokenAsync(ct);
    ///     })
    ///     .AddTable&lt;Todo, Guid&gt;(t =&gt; t.Id, t =&gt; t.Supabase("todos", AppJson.Default.Todo).OnDemand());
    /// </code></example>
    public static LiveSetBuilder AddSupabase(this LiveSetBuilder builder, Action<SupabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var services = builder.Services;
        services.AddHttpClient(HttpClientName);
        services.AddOptions<SupabaseOptions>().Configure(configure);
        services.TryAddScoped<SupabaseSession>();
        services.TryAddSingleton<PublicSupabaseSession>();
        services.TryAddScoped(static sp => new SupabaseRpc(sp.GetRequiredService<SupabaseSession>()));
        return builder;
    }

    /// <summary>
    /// Reads the table through PostgREST, keeps it current with Realtime, and saves inserts, updates and deletes through
    /// PostgREST unless the table sets its own handlers. The JSON property names are the column names. Needs
    /// <see cref="AddSupabase"/>, a single-column primary key, and the table in the <c>supabase_realtime</c> publication.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="table">The name of the table in the database.</param>
    /// <param name="rowInfo">The row's JSON contract, from a source-generated context.</param>
    /// <param name="configure">The schema, columns the database fills in, sharing and paging. Optional.</param>
    public static LiveTableBuilder<TRow, TKey> Supabase<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        string table,
        JsonTypeInfo<TRow> rowInfo,
        Action<SupabaseTableOptions<TRow>>? configure = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(rowInfo);
        var options = new SupabaseTableOptions<TRow>();
        configure?.Invoke(options);
        options.Validate();
        builder.JsonContract(rowInfo);
        SupabaseSourceSettings<TRow, TKey>? settings = null;
        var shares = new ConditionalWeakTable<LiveSetContainer, LiveSourceShare<TRow, TKey>>();
        Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory = services =>
        {
            SupabaseSession? session = options.IsPublic ? services.GetService<PublicSupabaseSession>() : services.GetService<SupabaseSession>();
            var source = new SupabaseLiveSourceFactory<TRow, TKey>(
                session ?? throw new InvalidOperationException("Set the Supabase project first: services.AddLiveSet().AddSupabase(o => { o.Url = ...; o.ApiKey = ...; })."),
                settings!);
            return options.IsPublic
                ? shares.GetValue(services.GetRequiredService<LiveSetContainer>(), static _ => LiveSourceSharing.ByKey<TRow, TKey>()).Share(source)
                : source;
        };
        builder.Source(factory);
        builder.AfterConfigure(configured =>
        {
            // Another connector may have been set after this one.
            if (ReferenceEquals(configured.Options.SourceFactory, factory))
            {
                settings = CreateSettings(configured, table, rowInfo, options);
                SetHandlers(configured);
            }
        });
        return builder;
    }

    /// <summary>
    /// Reads the table again and completes when the rows have been applied. Realtime doesn't report everything: use this
    /// after a <c>TRUNCATE</c>, or after a change to what the user's policies let them see. The persist callback of a
    /// multi-table transaction or a paced mutation waits for <see cref="SupabaseRefresh.Now"/> instead, which also keeps
    /// its optimistic rows until then.
    /// </summary>
    public static Task ResyncAsync<TRow, TKey>(this ILiveTable<TRow, TKey> table, CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table is LiveTable<TRow, TKey> live
            ? live.WaitForTokenAsync(SupabaseRefresh.Now, cancellationToken)
            : throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not read from Supabase.");
    }

    /// <summary>
    /// Shows the row your handler got back from the server in place of the optimistic one, without another request.
    /// Without this call, the row is read again when the handler returns.
    /// </summary>
    public static void ApplyServerRow<TRow, TKey>(this MutationContext<TRow, TKey> context, TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(row);
        var target = SupabaseWrites.Target<TRow, TKey>(context.Fence);
        context.AddDirectWriteRefresh(SupabaseWrites.Apply(
            context.Participant,
            [context.Transaction],
            context.Context,
            Optional.Some(context.Key),
            target,
            context.RegisterFenceProbe,
            SupabaseWrites.FromHandler<TRow, TKey>(context, [new(target.KeySelector(row), true, row)]),
            context.CancellationToken));
        context.HasDirectSourceWrite = true;
    }

    /// <summary>
    /// Shows the rows your batch handler got back from the server in place of the optimistic ones. Without this call,
    /// the batch's rows are read again when the handler returns.
    /// </summary>
    /// <param name="context">The batch.</param>
    /// <param name="rows">The saved rows.</param>
    /// <param name="deletedKeys">The keys of the rows that were deleted.</param>
    public static void ApplyServerRows<TRow, TKey>(
        this BatchMutationContext<TRow, TKey> context, IEnumerable<TRow> rows, IEnumerable<TKey>? deletedKeys = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(rows);
        var target = SupabaseWrites.Target<TRow, TKey>(context.Fence);
        context.AddDirectWriteRefresh(SupabaseWrites.Apply(
            context.Participant,
            context.AllTransactions,
            context.Context,
            Optional<TKey>.None,
            target,
            context.RegisterFenceProbe,
            SupabaseWrites.FromHandler<TRow, TKey>(context,
            [
                .. rows.Select(row => new SupabaseWrite<TRow, TKey>(target.KeySelector(row), true, row)),
                .. (deletedKeys ?? []).Select(static key => new SupabaseWrite<TRow, TKey>(key, false, default)),
            ]),
            context.CancellationToken));
        context.HasDirectSourceWrite = true;
    }

    private static SupabaseSourceSettings<TRow, TKey> CreateSettings<TRow, TKey>(
        LiveTableBuilder<TRow, TKey> builder, string table, JsonTypeInfo<TRow> rowInfo, SupabaseTableOptions<TRow> options)
        where TRow : notnull
        where TKey : notnull
    {
        var columns = builder.Options.GetColumnResolver(rowInfo);
        foreach (var (property, column) in builder.Options.ColumnMappings ?? [])
        {
            if (!string.Equals(columns.ToJsonName(column), column, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{typeof(TRow).Name}.{property} is mapped to the column '{column}' but is '{columns.ToJsonName(column)}' in JSON. PostgREST names JSON properties after columns, so use [JsonPropertyName(\"{column}\")] instead of Column(...).");
            }
        }

        var key = columns.EqualityKeyColumn ?? throw new InvalidOperationException(
            $"The Supabase table for {typeof(TRow).Name} needs a key that is one column (and not a floating-point number). Select it directly (t => t.Id), or name it with KeyColumn(...).");
        var readOnly = builder.Options.QueryProperties
            .Where(p => options.ReadOnlyProperties.Contains(p.Name))
            .Select(columns.ResolveProperty)
            .ToHashSet(StringComparer.Ordinal);
        return new SupabaseSourceSettings<TRow, TKey>(
            options.Schema,
            table,
            options.PageSize,
            options.ResyncInterval,
            options.IsPublic,
            builder.Options.SyncMode,
            builder.Options.KeySelector,
            builder.Options.Comparer,
            new SupabaseRowContract<TRow, TKey>(rowInfo, key, readOnly),
            columns);
    }

    private static void SetHandlers<TRow, TKey>(LiveTableBuilder<TRow, TKey> builder)
        where TRow : notnull
        where TKey : notnull
    {
        var options = builder.Options;
        var isDefault = options is { OnInsert: null, OnUpdate: null, OnDelete: null };
        builder.OnInsert(options.OnInsert is { } insert ? SupabaseWrites.Wrap(insert) : SupabaseWrites.InsertAsync);
        builder.OnUpdate(options.OnUpdate is { } update ? SupabaseWrites.Wrap(update) : SupabaseWrites.UpdateAsync);
        builder.OnDelete(options.OnDelete is { } delete ? SupabaseWrites.Wrap(delete) : SupabaseWrites.DeleteAsync);
        if (options.OnBatch is { } batch)
        {
            builder.OnBatch(SupabaseWrites.Wrap(batch));
        }
        else if (isDefault)
        {
            // An app that saves single rows its own way has to say how it saves many.
            builder.OnBatch(SupabaseWrites.BatchAsync);
        }
    }
}
