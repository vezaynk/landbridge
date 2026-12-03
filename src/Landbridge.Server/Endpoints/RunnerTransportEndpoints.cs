using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Services;

namespace Landbridge.Server.Endpoints;

public static class RunnerTransportEndpoints
{
    public static void MapRunnerTransportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/runner/inbox", async (
            HttpContext http,
            CredentialService credentials,
            RunnerBusService bus,
            CancellationToken ct) =>
        {
            var principal = await credentials.ValidateBearerAsync(http, "runner", ct);
            if (principal?.SubjectId is not { } runnerId)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            long afterSeq = 0;
            if (long.TryParse(http.Request.Query["after_seq"], out var parsedSeq))
            {
                afterSeq = parsedSeq;
            }

            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers.Connection = "keep-alive";
            http.Response.ContentType = "text/event-stream";
            await http.Response.Body.FlushAsync(ct);

            await bus.OnRunnerStreamOpenedAsync(runnerId, ct);
            try
            {
                long cursor = afterSeq;
                while (!ct.IsCancellationRequested)
                {
                    var pending = await bus.ReadPendingForRunnerAsync(runnerId, cursor, ct);
                    if (pending.Count > 0)
                    {
                        foreach (var env in pending)
                        {
                            var json = JsonSerializer.Serialize(env, LandbridgeJsonContext.Default.RunnerEnvelope);
                            await http.Response.WriteAsync($"data: {json}\n\n", ct);
                            cursor = env.Seq;
                        }

                        await http.Response.Body.FlushAsync(ct);
                        continue;
                    }

                    await bus.WaitForWakeOrTimeoutAsync(runnerId, TimeSpan.FromSeconds(15), ct);
                    await http.Response.WriteAsync(": keepalive\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Normal disconnect
            }
            finally
            {
                await bus.OnRunnerStreamClosedAsync(runnerId);
            }
        });

        app.MapPost("/runner/outbox", async (
            RunnerOutboxBatch batch,
            HttpContext http,
            CredentialService credentials,
            RunnerBusService bus,
            CancellationToken ct) =>
        {
            var principal = await credentials.ValidateBearerAsync(http, "runner", ct);
            if (principal?.SubjectId is not { } runnerId)
            {
                return Results.Unauthorized();
            }

            var authoritativeLabel = await bus.ProcessOutboxBatchAsync(runnerId, batch, ct);
            return Results.Json(
                new RunnerOutboxResponse(authoritativeLabel, runnerId),
                LandbridgeJsonContext.Default.RunnerOutboxResponse);
        });
    }
}
