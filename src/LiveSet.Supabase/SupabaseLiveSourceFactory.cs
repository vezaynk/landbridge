using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Supabase;

/// <summary>Creates the source of one <c>.Supabase(...)</c> table in one scope.</summary>
internal sealed class SupabaseLiveSourceFactory<TRow, TKey>(SupabaseSession session, SupabaseSourceSettings<TRow, TKey> settings)
    : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly ConditionalWeakTable<LiveContext, string> _unidentified = [];

    public bool IsRequestDependent => !settings.IsPublic;

    public JsonTypeInfo<TRow>? RowTypeInfo => settings.Table.Contract.RowInfo;

    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = $"supabase:{session.Options.ResolveRest().Authority}:{settings.Table.Schema}.{settings.Table.Name}:";
        if (settings.IsPublic)
        {
            return new LiveSourceRef(name + "public");
        }

        // Nothing is shared by this key: every scope has its own source. It decides when a table must start over for
        // another user or tenant, and which rows a prerendered page may hand over.
        var partition = request.Context.PartitionKey is { } key
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
            : _unidentified.GetValue(request.Context, static _ => Guid.NewGuid().ToString("N"));
        return new LiveSourceRef(name + partition);
    }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        var sync = new SupabaseLiveSync<TRow, TKey>(session, settings, settings.Mode == LiveSyncMode.OnDemand ? null : seed);
        return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed, subsetLoader: settings.Mode == LiveSyncMode.Eager ? null : sync);
    }
}
