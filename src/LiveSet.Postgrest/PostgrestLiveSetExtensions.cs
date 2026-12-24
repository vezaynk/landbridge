using System.Diagnostics.CodeAnalysis;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json.Serialization.Metadata;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet.Postgrest;

/// <summary>Registers LiveSet tables that read and save through a PostgREST API.</summary>
public static class PostgrestLiveSetExtensions
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> used for PostgREST, to configure it (a gateway's API key, a timeout,
    /// resilience): <c>services.AddHttpClient(PostgrestLiveSetExtensions.HttpClientName)</c>.
    /// </summary>
    public const string HttpClientName = "LiveSet.Postgrest";

    /// <summary>Sets the PostgREST API for the app's <c>.Postgrest(...)</c> tables.</summary>
    /// <example><code>
    /// services.AddLiveSet()
    ///     .AddPostgrest(o =&gt;
    ///     {
    ///         o.Url = new Uri("https://api.example.com/");
    ///         o.AccessToken = (request, ct) =&gt; request.Services.GetRequiredService&lt;MySession&gt;().GetAccessTokenAsync(ct);
    ///     })
    ///     .AddTable&lt;Todo, Guid&gt;(t =&gt; t.Id, t =&gt; t.Postgrest("todos", AppJson.Default.Todo).OnDemand());
    /// </code></example>
    public static LiveSetBuilder AddPostgrest(this LiveSetBuilder builder, Action<PostgrestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var services = builder.Services;
        services.AddHttpClient(HttpClientName);
        services.AddOptions<PostgrestOptions>().Configure(configure);
        services.TryAddSingleton<PostgrestServer>();
        services.TryAddScoped(static sp =>
        {
            var server = sp.GetRequiredService<PostgrestServer>();
            return new PostgrestRpc(server.Rest, async ct =>
            {
                var context = await sp.GetRequiredService<ILiveContext>().Context.FirstAsync().ToTask(ct).ConfigureAwait(false);
                return await server.GetTokenAsync(new FetchRequest(sp, context), ct).ConfigureAwait(false);
            });
        });
        return builder;
    }

    /// <summary>
    /// Reads the table through PostgREST, and saves inserts, updates and deletes through it unless the table sets its own
    /// handlers. It is a <c>.Fetch(...)</c> table: PostgREST doesn't report changes, so other people's appear with the
    /// next pull (<c>PollEvery</c>, <c>RefreshAsync</c>), and Fetch's <c>Public()</c> and direct writes work on it. Unlike
    /// other Fetch tables, every scope reads for itself with its own token, unless the table is <c>Public()</c>. The
    /// JSON property names are the column names. Needs <see cref="AddPostgrest"/> and a primary key,
    /// which is the table's key: <c>t =&gt; t.Id</c>, or <c>t =&gt; (t.A, t.B)</c> for several columns.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="table">The name of the table or view in the database.</param>
    /// <param name="rowInfo">The row's JSON contract, from a source-generated context.</param>
    /// <param name="configure">The schema, columns the database fills in, and paging. Optional.</param>
    /// <param name="fetch">Polling and how failed pulls are handled. Optional.</param>
    public static LiveTableBuilder<TRow, TKey> Postgrest<TRow, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        string table,
        JsonTypeInfo<TRow> rowInfo,
        Action<PostgrestTableOptions<TRow>>? configure = null,
        Action<LiveFetchOptions>? fetch = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(rowInfo);
        var options = new PostgrestTableOptions<TRow>();
        configure?.Invoke(options);
        options.Validate();
        builder.JsonContract(rowInfo);
        PostgrestTable<TRow, TKey>? settings = null;
        var createKey = PostgrestTable<TRow, TKey>.KeyFactory(typeof(TKey));
        object? source = null;

        // Before Fetch's own step, which adds a pull after the handlers it finds.
        builder.AfterConfigure(configured =>
        {
            // Another connector may have been set after this one.
            if (ReferenceEquals(configured.Options.SourceFactory, source))
            {
                settings = PostgrestTable<TRow, TKey>.Create(
                    configured, table, rowInfo, createKey, options.Schema, options.PageSize, options.ReadOnlyProperties);
                SetHandlers(configured, new PostgrestHandlers<TRow, TKey>(settings, () => FetchLiveSetExtensions.IsPublic(configured)));
            }
        });
        builder.Fetch(
            async Task<IEnumerable<TRow>> (request, ct) =>
            {
                if (request.Subset is { } empty && PostgrestFilter.IsAlwaysEmpty(empty))
                {
                    return [];
                }

                var server = PostgrestServer.Of(request.Services);
                var token = FetchLiveSetExtensions.IsPublic(builder) ? null : await server.GetTokenAsync(request, ct).ConfigureAwait(false);
                var reader = new PostgrestReader<TRow, TKey>(server.Rest, settings!);
                var rows = request.Subset is { } subset
                    ? await reader.ReadSubsetAsync(subset, settings!.Columns, static () => false, token, ct).ConfigureAwait(false)
                    : await reader.ReadAllAsync(token, ct).ConfigureAwait(false);
                return rows.Select(static r => r.Row);
            },
            fetch);

        // A policy can read any claim of the token, so nobody else's rows are safe to show, not even the same user's.
        FetchLiveSetExtensions.PerScope(builder);
        source = builder.Options.SourceFactory;
        return builder;
    }

    private static void SetHandlers<TRow, TKey>(LiveTableBuilder<TRow, TKey> builder, PostgrestHandlers<TRow, TKey> handlers)
        where TRow : notnull
        where TKey : notnull
    {
        var options = builder.Options;
        if (options is { OnInsert: null, OnUpdate: null, OnDelete: null, OnBatch: null })
        {
            // An app that saves single rows its own way has to say how it saves many.
            builder.OnBatch(handlers.BatchAsync);
        }

        builder.OnInsert(options.OnInsert ?? handlers.InsertAsync);
        builder.OnUpdate(options.OnUpdate ?? handlers.UpdateAsync);
        builder.OnDelete(options.OnDelete ?? handlers.DeleteAsync);
    }
}
