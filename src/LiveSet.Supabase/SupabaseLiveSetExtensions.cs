using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using LiveSet;
using LiveSet.Postgrest;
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
    /// <see cref="AddSupabase"/>, a primary key, and the table in the <c>supabase_realtime</c> publication. The primary key is
    /// the table's key: <c>t =&gt; t.Id</c>, or <c>t =&gt; (t.A, t.B)</c> for several columns.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="table">The name of the table in the database.</param>
    /// <param name="rowInfo">The row's JSON contract, from a source-generated context.</param>
    /// <param name="configure">The schema, columns the database fills in, sharing and paging. Optional.</param>
    public static LiveTableBuilder<TRow, TKey> Supabase<TRow, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TKey>(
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
        var createKey = PostgrestTable<TRow, TKey>.KeyFactory(typeof(TKey));
        var shares = new ConditionalWeakTable<LiveSetContainer, LiveSourceShare<TRow, TKey>>();
        Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory = services =>
        {
            SupabaseSession? session = builder.Options.IsPublic ? services.GetService<PublicSupabaseSession>() : services.GetService<SupabaseSession>();
            var source = new SupabaseLiveSourceFactory<TRow, TKey>(
                session ?? throw new InvalidOperationException("Set the Supabase project first: services.AddLiveSet().AddSupabase(o => { o.Url = ...; o.ApiKey = ...; })."),
                settings!);
            return builder.Options.IsPublic
                ? shares.GetValue(services.GetRequiredService<LiveSetContainer>(), static _ => LiveSourceSharing.ByKey<TRow, TKey>()).Share(source)
                : source;
        };
        builder.Source(factory);
        builder.AfterConfigure(configured =>
        {
            settings = new SupabaseSourceSettings<TRow, TKey>(
                PostgrestTable<TRow, TKey>.Create(configured, table, rowInfo, createKey, options.Schema, options.PageSize, options.ReadOnlyProperties),
                options.PollInterval,
                builder.Options.IsPublic,
                configured.Options.SyncMode,
                configured.Options.Comparer);
            SetHandlers(configured, settings.Table.Contract.WritesKey);
        });
        return builder;
    }

    private static void SetHandlers<TRow, TKey>(LiveTableBuilder<TRow, TKey> builder, bool writesKey)
        where TRow : notnull
        where TKey : notnull
    {
        var options = builder.Options;
        var isDefault = options is { OnInsert: null, OnUpsert: null, OnUpdate: null, OnDelete: null };
        builder.OnInsert(options.OnInsert is { } insert ? SupabaseWrites.Wrap(insert) : SupabaseWrites.InsertAsync);
        if (options.OnUpsert is { } upsert)
        {
            builder.OnUpsert(SupabaseWrites.Wrap(upsert));
        }
        else if (writesKey)
        {
            builder.OnUpsert(SupabaseWrites.UpsertAsync);
        }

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
