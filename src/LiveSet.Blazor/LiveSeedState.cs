using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LiveSet.Blazor.Internal;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor;

/// <summary>
/// Prerender seeding for tables (spec §8.3), scoped, registered by <see cref="LiveSetBlazorExtensions.AddBlazor"/>.
/// </summary>
/// <remarks>
/// <para>Opt a table in with <c>LiveComponentBase.UsePersistedTable</c> from <c>OnInitialized</c> of an interactive
/// component (one with an <c>@rendermode</c>, not a static shell when <c>@rendermode</c> sits on a child) before any
/// query over the table. That registers an instance callback on the component so Blazor infers its render mode and each
/// callback writes only the tables that component opted into. Then:</para>
/// <list type="bullet">
/// <item><b>While prerendering</b>, when <see cref="PersistentComponentState"/> persists, the table's
/// <see cref="ILiveTableSeeding{TRow}.CreateSeed"/> (its visible synced rows, source key and resume token) is written
/// under the table's key for that component's render mode. Nothing is written while the table isn't synced, so await
/// <see cref="LiveQuery{TView}.WaitForLoadAsync"/> in <c>OnInitializedAsync</c> to prerender synced content.</item>
/// <item><b>On the interactive side</b>, the persisted seed is passed to <see cref="ILiveTableSeeding{TRow}.TrySeed"/>
/// before the table first connects. The table uses it only if the source key matches the source it resolves for the
/// current user and no pooled collection exists yet; it then shows the rows at once with <c>IsSynced = false</c> and
/// resumes from the token. Otherwise the seed is ignored and the table syncs normally.</item>
/// </list>
/// <para>Rows are serialized through the table's <c>LiveTableBuilder.Persist(JsonTypeInfo)</c> contract (or the one
/// passed here); nothing uses reflection-based JSON. Tables without a contract are skipped. Each table is restored once
/// per scope and written at most once per store. On Blazor Server no seeding is needed, but enabling it is harmless.</para>
/// </remarks>
public sealed class LiveSeedState : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly PersistentComponentState? _state;
    private readonly Dictionary<string, Entry> _tables = new(StringComparer.Ordinal);
    private readonly List<ArmedTable> _directArmed = [];
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>Creates the service. <see cref="PersistentComponentState"/> is optional (absent outside Blazor hosts).</summary>
    public LiveSeedState(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _state = services.GetService<PersistentComponentState>();
    }

    /// <summary>Why the seeding entry points carry <see cref="RequiresDynamicCodeAttribute"/>.</summary>
    internal const string SeedingRequirement = "Prerender seeding stores the seed through PersistentComponentState's reflection-based JSON API (the byte API is internal). Blazor Server and WebAssembly support it; Native AOT does not.";

    /// <summary>The persistence key used for a table unless one is given: <c>LiveSet:{TRow}/{TKey}</c> (full type names).</summary>
    public static string DefaultKey<TRow, TKey>() => $"LiveSet:{typeof(TRow).FullName}/{typeof(TKey).FullName}";

    /// <summary>
    /// Opts <paramref name="table"/> into prerender seeding: restores a persisted seed into it now (if one was
    /// persisted under <paramref name="key"/>) and remembers it for <see cref="Save"/>. Does not register a
    /// persisting callback; <c>UsePersistedTable</c> does that on the component.
    /// </summary>
    /// <param name="table">The scoped table; must also implement <see cref="ILiveTableSeeding{TRow}"/> (LiveSet tables do).</param>
    /// <param name="typeInfo">The row contract; defaults to the table's <c>LiveTableOptions.PersistTypeInfo</c>.</param>
    /// <param name="key">The persistence key; defaults to <see cref="DefaultKey{TRow, TKey}"/>.</param>
    /// <returns>Whether seeding is enabled for the table (a row contract exists and component state is available).</returns>
    [RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    [RequiresDynamicCode(LiveSeedState.SeedingRequirement)]
    public bool Persist<TRow, TKey>(ILiveTable<TRow, TKey> table, JsonTypeInfo<TRow>? typeInfo = null, string? key = null)
        where TRow : notnull
        where TKey : notnull =>
        Arm(table, SeedRenderMode.Default, typeInfo, key, registerDirectSaver: true) is not null;

    [RequiresUnreferencedCode(SeedingRequirement)]
    [RequiresDynamicCode(SeedingRequirement)]
    internal ArmedTable? Arm<TRow, TKey>(
        ILiveTable<TRow, TKey> table,
        SeedRenderMode mode,
        JsonTypeInfo<TRow>? typeInfo = null,
        string? key = null,
        bool registerDirectSaver = false)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        key ??= DefaultKey<TRow, TKey>();
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (!_tables.TryGetValue(key, out var entry))
            {
                typeInfo ??= _services.GetService<LiveTableOptions<TRow, TKey>>()?.PersistTypeInfo;
                if (_state is null || typeInfo is null || table is not ILiveTableSeeding<TRow> seeding)
                {
                    _tables[key] = Entry.Disabled;
                    return null;
                }

                if (TryTake(_state, key, out var payload))
                {
                    LiveSeed<TRow>? seed;
                    try
                    {
                        seed = LiveSeedSerializer.Deserialize(payload, typeInfo);
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                    {
                        // A seed from an incompatible build (or a malformed one, e.g. a wrong token type): sync normally.
                        seed = null;
                    }

                    if (seed is not null)
                    {
                        seeding.TrySeed(seed);
                    }
                }

                var state = _state;
                var contract = typeInfo;
                entry = new Entry(() =>
                {
                    if (seeding.CreateSeed() is { } current)
                    {
                        PersistBytes(state, key, LiveSeedSerializer.Serialize(current, contract));
                    }
                });
                _tables[key] = entry;
            }

            if (!entry.Enabled)
            {
                return null;
            }

            if (mode == SeedRenderMode.Auto)
            {
                entry.AutoHolders++;
            }

            var armed = new ArmedTable(this, entry, mode);
            if (registerDirectSaver)
            {
                _directArmed.Add(armed);
            }

            return armed;
        }
    }

    internal static SeedRenderMode ClassifyMode(IComponentRenderMode? renderMode) => renderMode switch
    {
        InteractiveAutoRenderMode => SeedRenderMode.Auto,
        InteractiveServerRenderMode => SeedRenderMode.Server,
        InteractiveWebAssemblyRenderMode => SeedRenderMode.WebAssembly,
        _ => SeedRenderMode.Default,
    };

    /// <summary>Writes seeds registered directly via <see cref="Persist{TRow, TKey}"/>.</summary>
    internal void Save()
    {
        ArmedTable[] pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            pending = [.. _directArmed];
        }

        foreach (var item in pending)
        {
            item.Save();
        }
    }

    private void SaveEntry(Entry entry, SeedRenderMode mode)
    {
        lock (_gate)
        {
            if (_disposed || !entry.Enabled)
            {
                return;
            }

            // EndpointHtmlRenderer copies InteractiveAuto entries into both the Server and WebAssembly stores using
            // Dictionary.Add, which throws if Server or WebAssembly also wrote the same key. Let Auto write it once.
            if (mode != SeedRenderMode.Auto && entry.AutoHolders > 0)
            {
                return;
            }

            if (mode == SeedRenderMode.Default && entry.WrittenModes.Count > 0)
            {
                return;
            }

            if (!entry.WrittenModes.Add(mode))
            {
                return;
            }
        }

        entry.Write!();
    }

    private void ReleaseArmed(Entry entry, SeedRenderMode mode)
    {
        if (mode != SeedRenderMode.Auto)
        {
            return;
        }

        lock (_gate)
        {
            if (entry.AutoHolders > 0)
            {
                entry.AutoHolders--;
            }
        }
    }

    /// <summary>Stops persisting.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _tables.Clear();
            _directArmed.Clear();
        }
    }

    // PersistentComponentState's public API is JSON only (the byte API is internal on .NET 8 and 10). The payload travels
    // as a JSON string; no user type goes through reflection-based serialization, but the framework's generic JSON entry
    // points still require dynamic code, which Native AOT reports inside the framework. So the requirement is declared
    // on the public entry points rather than suppressed here.
    [RequiresUnreferencedCode(SeedingRequirement)]
    [RequiresDynamicCode(SeedingRequirement)]
    private static bool TryTake(PersistentComponentState state, string key, [NotNullWhen(true)] out byte[]? payload)
    {
        if (state.TryTakeFromJson<string>(key, out var text) && text is not null)
        {
            payload = System.Text.Encoding.UTF8.GetBytes(text);
            return true;
        }

        payload = null;
        return false;
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    [RequiresDynamicCode(SeedingRequirement)]
    private static void PersistBytes(PersistentComponentState state, string key, byte[] payload)
    {
        try
        {
            state.PersistAsJson(key, System.Text.Encoding.UTF8.GetString(payload));
        }
        catch (ArgumentException ex) when (ex.Message.Contains("already a persisted object under the same key", StringComparison.Ordinal))
        {
            // Another component opted into this table and already wrote it for the current store.
        }
    }

    internal enum SeedRenderMode
    {
        Default,
        Server,
        WebAssembly,
        Auto,
    }

    internal sealed class Entry(Action? write)
    {
        public static Entry Disabled { get; } = new(null);

        public Action? Write { get; } = write;

        public bool Enabled => Write is not null;

        public int AutoHolders { get; set; }

        public HashSet<SeedRenderMode> WrittenModes { get; } = [];
    }

    internal sealed class ArmedTable(LiveSeedState owner, Entry entry, SeedRenderMode mode) : IDisposable
    {
        private int _disposed;

        public void Save() => owner.SaveEntry(entry, mode);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseArmed(entry, mode);
            }
        }
    }
}
