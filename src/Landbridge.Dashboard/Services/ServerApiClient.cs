using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Landbridge.Contracts;

namespace Landbridge.Dashboard.Services;

public sealed class ServerApiClient(HttpClient http, IConfiguration configuration)
{
    public const string TxIdHeaderName = "X-Postgres-TxId";

    public string PublicServerUrl =>
        (configuration["Landbridge:PublicServerUrl"] ?? http.BaseAddress?.ToString() ?? "http://127.0.0.1:5050").TrimEnd('/');

    private HttpRequestMessage CreateAuthorizedPost<T>(string path, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, typeInfo),
        };
        var apiKey = configuration["Landbridge:OperatorApiKey"] ?? "dev";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return req;
    }

    private HttpRequestMessage CreateAuthorizedEmptyPost(string path)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        var apiKey = configuration["Landbridge:OperatorApiKey"] ?? "dev";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return req;
    }

    private static ulong? TryReadTxId(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues(TxIdHeaderName, out var values))
        {
            foreach (var raw in values)
            {
                if (ulong.TryParse(raw, CultureInfo.InvariantCulture, out var txid))
                {
                    return txid;
                }
            }
        }

        return null;
    }

    public async Task<ResolveAttentionHttpResponse> ResolveAttentionAsync(Guid id, string decision, string? optionId = null, string? answer = null, CancellationToken ct = default)
    {
        var payload = new ResolveAttentionHttpRequest(decision, optionId, answer);
        using var req = CreateAuthorizedPost($"/api/operator/attention/{id}/resolve", payload, LandbridgeJsonContext.Default.ResolveAttentionHttpRequest);
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            return new ResolveAttentionHttpResponse(false);
        }

        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse, ct))
            ?? new ResolveAttentionHttpResponse(true);
    }

    public async Task<ulong?> RevokeRunnerAsync(Guid runnerId, CancellationToken ct = default)
    {
        using var req = CreateAuthorizedEmptyPost($"/api/operator/runners/{runnerId}/revoke");
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return TryReadTxId(resp);
    }

    public async Task<ulong?> UpdateRunnerLabelAsync(Guid runnerId, string label, CancellationToken ct = default)
    {
        var payload = new UpdateRunnerLabelRequest(label);
        using var req = CreateAuthorizedPost($"/api/operator/runners/{runnerId}/label", payload, LandbridgeJsonContext.Default.UpdateRunnerLabelRequest);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return TryReadTxId(resp);
    }

    public async Task<ulong?> RevokeScopeAsync(Guid scopeId, CancellationToken ct = default)
    {
        using var req = CreateAuthorizedEmptyPost($"/api/operator/scopes/{scopeId}/revoke");
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return TryReadTxId(resp);
    }

    public async Task RegisterRemoteAcpAsync(string label, string endpointUrl, string? authHeader, CancellationToken ct = default)
    {
        var payload = new RegisterRemoteAcpRequest(label, endpointUrl, authHeader);
        using var req = CreateAuthorizedPost("/api/operator/runners/remote-acp", payload, LandbridgeJsonContext.Default.RegisterRemoteAcpRequest);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SendSessionMessageAsync(Guid sessionId, string body, CancellationToken ct = default)
    {
        var payload = new OperatorSessionMessageRequest("prompt", body);
        using var req = CreateAuthorizedPost($"/api/operator/sessions/{sessionId}/message", payload, LandbridgeJsonContext.Default.OperatorSessionMessageRequest);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<ulong?> StopSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        using var req = CreateAuthorizedEmptyPost($"/api/operator/sessions/{sessionId}/stop");
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return TryReadTxId(resp);
    }

    public async Task<ulong?> UpdateClassifierWebhookAsync(string? webhookUrl, Guid? scopeId = null, CancellationToken ct = default)
    {
        var payload = new UpdateClassifierWebhookRequest(webhookUrl, scopeId);
        using var req = CreateAuthorizedPost("/api/operator/settings/classifier", payload, LandbridgeJsonContext.Default.UpdateClassifierWebhookRequest);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return TryReadTxId(resp);
    }

    public async Task<MintLeadScopeResponse> MintLeadScopeAsync(string label, CancellationToken ct = default)
    {
        var payload = new MintLeadScopeRequest(label);
        using var req = CreateAuthorizedPost("/api/operator/scopes/mint-lead", payload, LandbridgeJsonContext.Default.MintLeadScopeRequest);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.MintLeadScopeResponse, ct))!;
    }
}
