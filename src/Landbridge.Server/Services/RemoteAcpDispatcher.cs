using System.Collections.Concurrent;
using System.Text.Json;
using Landbridge.Acp;
using Landbridge.Contracts;

namespace Landbridge.Server.Services;

public sealed class RemoteAcpDispatcher : IRemoteAcpDispatcher, IAsyncDisposable
{
    private readonly IServiceProvider _services;
    private readonly AcpRunnerModule _acpModule;
    private readonly ConcurrentDictionary<Guid, ServerModuleContext> _contexts = new();

    public RemoteAcpDispatcher(IServiceProvider services, ILogger<AcpRunnerModule> logger)
    {
        _services = services;
        var remoteProfiles = new Dictionary<string, AcpHarnessProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["remote"] = new("remote", []),
        };
        var transport = new CompositeAcpTransport(_ => null);
        _acpModule = new AcpRunnerModule(transport, () => remoteProfiles, logger);
    }

    public Task DispatchToRemoteRunnerAsync(RunnerEnvelope envelope, CancellationToken ct)
    {
        var ctx = _contexts.GetOrAdd(envelope.RunnerId, id => new ServerModuleContext(id, _services));
        return _acpModule.HandleEnvelopeAsync(envelope, ctx, ct);
    }

    public ValueTask DisposeAsync() => _acpModule.DisposeAsync();

    private sealed class ServerModuleContext(Guid runnerId, IServiceProvider services) : IModuleContext
    {
        public Guid RunnerId => runnerId;

        public async ValueTask EmitAsync(string type, JsonElement payload, string? traceparent = null, CancellationToken ct = default)
        {
            var bus = services.GetRequiredService<RunnerBusService>();
            var ev = new RunnerOutboundEvent(Guid.CreateVersion7(), "acp", type, payload.Clone(), traceparent);
            await bus.ProcessOutboundEventAsync(runnerId, ev, ct);
        }
    }
}
