using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
/// <para>Opt a table in with <c>LiveComponentBase.UsePersistedTable</c> (or <see cref="Persist{TRow, TKey}"/> for
/// components that do not inherit <see cref="LiveComponentBase"/>) from <c>OnInitialized</c> of an interactive
/// component (one with an <c>@rendermode</c>, not a static shell when <c>@rendermode</c> sits on a child) before any
/// query over the table. Each registration is bound to that component and its render mode, so each persisting callback
/// writes only the tables that component opted into. Then:</para>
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
    private readonly Dictionary<IComponent, ComponentRegistration> _components = new(ReferenceEqualityComparer.Instance);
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
    /// Opts <paramref name="table"/> into prerender seeding for <paramref name="component"/>: restores a persisted seed
    /// into the table now (if one was persisted under <paramref name="key"/>) and registers a persisting callback bound
    /// to <paramref name="component"/>'s render mode so only the tables <paramref name="component"/> opted into are
    /// written for that mode. Call <see cref="Release"/> if <paramref name="component"/> is disposed before the scope.
    /// </summary>
    /// <param name="component">The component opting into seeding; on a multi-mode host it must carry a render mode.</param>
    /// <param name="table">The scoped table; must also implement <see cref="ILiveTableSeeding{TRow}"/> (LiveSet tables do).</param>
    /// <param name="typeInfo">The row contract; defaults to the table's <c>LiveTableOptions.PersistTypeInfo</c>.</param>
    /// <param name="key">The persistence key; defaults to <see cref="DefaultKey{TRow, TKey}"/>.</param>
    /// <returns>Whether seeding is enabled for the table on <paramref name="component"/>.</returns>
    [RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    [RequiresDynamicCode(LiveSeedState.SeedingRequirement)]
    public bool Persist<TRow, TKey>(IComponent component, ILiveTable<TRow, TKey> table, JsonTypeInfo<TRow>? typeInfo = null, string? key = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(table);
        if (_state is null || !TryResolvePersistenceMode(component, out var assigned, out var mode))
        {
            return false;
        }

        key ??= DefaultKey<TRow, TKey>();
        ComponentRegistration? toRegister = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (!_tables.TryGetValue(key, out var entry))
            {
                typeInfo ??= _services.GetService<LiveTableOptions<TRow, TKey>>()?.PersistTypeInfo;
                if (typeInfo is null || table is not ILiveTableSeeding<TRow> seeding)
                {
                    return false;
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

            if (!_components.TryGetValue(component, out var reg))
            {
                reg = new ComponentRegistration(this);
                _components[component] = reg;
                toRegister = reg;
            }

            if (reg.Keys.Add(key))
            {
                if (mode == SeedRenderMode.Auto)
                {
                    entry.AutoHolders++;
                }

                reg.Armed.Add(new ArmedEntry(entry, mode));
            }
        }

        if (toRegister is not null)
        {
            var subscription = assigned is not null
                ? _state.RegisterOnPersisting(toRegister.PersistAsync, assigned)
                : _state.RegisterOnPersisting(toRegister.PersistAsync);
            bool keep;
            lock (_gate)
            {
                keep = !_disposed
                    && !toRegister.Disposed
                    && _components.TryGetValue(component, out var current)
                    && ReferenceEquals(current, toRegister);
                if (keep)
                {
                    toRegister.SetSubscription(subscription);
                }
            }

            if (!keep)
            {
                subscription.Dispose();
            }
        }

        return true;
    }

    /// <summary>Releases any persisting callback and table registrations held for <paramref name="component"/>.</summary>
    public void Release(IComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        PersistingComponentStateSubscription subscription;
        bool hasSubscription;
        lock (_gate)
        {
            if (!_components.Remove(component, out var reg))
            {
                return;
            }

            subscription = reg.DetachUnderGate(out hasSubscription);
        }

        if (hasSubscription)
        {
            subscription.Dispose();
        }
    }

    private void SaveEntry(Entry entry, SeedRenderMode mode)
    {
        lock (_gate)
        {
            if (_disposed)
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

        entry.Write();
    }

    /// <summary>Stops persisting and releases every component registration in this scope.</summary>
    public void Dispose()
    {
        List<PersistingComponentStateSubscription>? subscriptions = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var reg in _components.Values)
            {
                var sub = reg.DetachUnderGate(out var hasSub);
                if (hasSub)
                {
                    (subscriptions ??= []).Add(sub);
                }
            }

            _components.Clear();
            _tables.Clear();
        }

        if (subscriptions is not null)
        {
            foreach (var sub in subscriptions)
            {
                sub.Dispose();
            }
        }
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    [RequiresDynamicCode(SeedingRequirement)]
    private bool TryResolvePersistenceMode(IComponent component, out IComponentRenderMode? assigned, out SeedRenderMode mode)
    {
        var componentRenderer = GetRendererFromComponent(component);
        assigned = componentRenderer is not null ? GetAssignedRenderMode(component) : null;

        var renderer = componentRenderer ?? GetActiveEndpointRenderer(_services);
        if (renderer is not null
            && string.Equals(renderer.GetType().FullName, "Microsoft.AspNetCore.Components.Endpoints.EndpointHtmlRenderer", StringComparison.Ordinal))
        {
            if (assigned is null && !TryGetEndpointRenderMode(renderer, component, out assigned))
            {
                mode = default;
                return false;
            }

            var configured = GetConfiguredRenderModeCount(renderer);
            if (configured == 0)
            {
                mode = default;
                return false;
            }

            if (assigned is null && configured != 1)
            {
                // On a multi-mode host (or without endpoint metadata), ComponentStatePersistenceManager.InferRenderModes
                // drops or rejects callbacks with no render mode. Only a single-mode endpoint skips inference.
                mode = default;
                return false;
            }
        }

        mode = ClassifyMode(assigned);
        return true;
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    private static IComponentRenderMode? GetAssignedRenderMode(IComponent component)
    {
#if NET9_0_OR_GREATER
        if (component is LiveComponentBase live)
        {
            return live.ComponentAssignedRenderMode;
        }

        if (component is ComponentBase)
        {
            return typeof(ComponentBase)
                .GetProperty("AssignedRenderMode", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(component) as IComponentRenderMode;
        }
#endif
        return null;
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    private static object? GetRendererFromComponent(IComponent component)
    {
        if (component is not ComponentBase)
        {
            return null;
        }

        var handle = typeof(ComponentBase)
            .GetField("_renderHandle", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(component);
        return handle?.GetType()
            .GetField("_renderer", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(handle);
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    private static object? GetActiveEndpointRenderer(IServiceProvider services)
    {
        var prerendererType = Type.GetType("Microsoft.AspNetCore.Components.Endpoints.IComponentPrerenderer, Microsoft.AspNetCore.Components.Endpoints");
        var prerenderer = prerendererType is not null ? services.GetService(prerendererType) : null;
        if (prerenderer is null
            || !string.Equals(prerenderer.GetType().FullName, "Microsoft.AspNetCore.Components.Endpoints.EndpointHtmlRenderer", StringComparison.Ordinal))
        {
            return null;
        }

        // EndpointHtmlRenderer is registered as a scoped service even inside interactive Server circuits; HttpContext is
        // non-null only while it is actively prerendering an HTTP endpoint.
        var httpContext = prerenderer.GetType()
            .GetProperty("HttpContext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(prerenderer);
        return httpContext is not null ? prerenderer : null;
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    private static bool TryGetEndpointRenderMode(object endpointHtmlRenderer, IComponent component, out IComponentRenderMode? assigned)
    {
        var method = endpointHtmlRenderer.GetType().GetMethod(
            "GetComponentRenderMode",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(IComponent)]);
        if (method is null)
        {
            assigned = null;
            return true;
        }

        try
        {
            assigned = method.Invoke(endpointHtmlRenderer, [component]) as IComponentRenderMode;
            return true;
        }
        catch (TargetInvocationException)
        {
            // Component is not attached to the active EndpointHtmlRenderer.
            assigned = null;
            return false;
        }
    }

    [RequiresUnreferencedCode(SeedingRequirement)]
    private static int GetConfiguredRenderModeCount(object endpointHtmlRenderer)
    {
        var httpContext = endpointHtmlRenderer.GetType()
            .GetProperty("HttpContext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(endpointHtmlRenderer);
        if (httpContext is null)
        {
            return -1;
        }

        var features = httpContext.GetType().GetProperty("Features")?.GetValue(httpContext);
        var featureType = Type.GetType("Microsoft.AspNetCore.Http.Features.IEndpointFeature, Microsoft.AspNetCore.Http.Abstractions");
        var endpointFeature = featureType is not null
            ? features?.GetType().GetProperty("Item", [typeof(Type)])?.GetValue(features, [featureType])
            : null;
        var endpoint = endpointFeature?.GetType().GetProperty("Endpoint")?.GetValue(endpointFeature);
        if (endpoint?.GetType().GetProperty("Metadata")?.GetValue(endpoint) is not IEnumerable metadata)
        {
            return -1;
        }

        object? configuredMetadata = null;
        foreach (var item in metadata)
        {
            if (item is not null
                && string.Equals(item.GetType().FullName, "Microsoft.AspNetCore.Components.Endpoints.ConfiguredRenderModesMetadata", StringComparison.Ordinal))
            {
                configuredMetadata = item;
            }
        }

        if (configuredMetadata?.GetType().GetProperty("ConfiguredRenderModes")?.GetValue(configuredMetadata) is Array modes)
        {
            return modes.Length;
        }

        return -1;
    }

    private static SeedRenderMode ClassifyMode(IComponentRenderMode? renderMode) => renderMode switch
    {
        InteractiveAutoRenderMode => SeedRenderMode.Auto,
        InteractiveServerRenderMode => SeedRenderMode.Server,
        InteractiveWebAssemblyRenderMode => SeedRenderMode.WebAssembly,
        _ => SeedRenderMode.Default,
    };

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

    private enum SeedRenderMode
    {
        Default,
        Server,
        WebAssembly,
        Auto,
    }

    private sealed class Entry(Action write)
    {
        public Action Write { get; } = write;

        public int AutoHolders { get; set; }

        public HashSet<SeedRenderMode> WrittenModes { get; } = [];
    }

    private readonly record struct ArmedEntry(Entry Entry, SeedRenderMode Mode);

    private sealed class ComponentRegistration(LiveSeedState owner)
    {
        private PersistingComponentStateSubscription _subscription;
        private bool _hasSubscription;

        public bool Disposed { get; private set; }

        public List<ArmedEntry> Armed { get; } = [];

        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        public void SetSubscription(PersistingComponentStateSubscription subscription)
        {
            _subscription = subscription;
            _hasSubscription = true;
        }

        public PersistingComponentStateSubscription DetachUnderGate(out bool hasSubscription)
        {
            Disposed = true;
            foreach (var item in Armed)
            {
                if (item.Mode == SeedRenderMode.Auto && item.Entry.AutoHolders > 0)
                {
                    item.Entry.AutoHolders--;
                }
            }

            Armed.Clear();
            Keys.Clear();
            hasSubscription = _hasSubscription;
            _hasSubscription = false;
            var sub = _subscription;
            _subscription = default;
            return sub;
        }

        public Task PersistAsync()
        {
            ArmedEntry[] snapshot;
            lock (owner._gate)
            {
                if (owner._disposed || Disposed || Armed.Count == 0)
                {
                    return Task.CompletedTask;
                }

                snapshot = [.. Armed];
            }

            foreach (var item in snapshot)
            {
                owner.SaveEntry(item.Entry, item.Mode);
            }

            return Task.CompletedTask;
        }
    }
}
