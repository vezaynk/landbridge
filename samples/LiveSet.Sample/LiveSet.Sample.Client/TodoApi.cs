using System.Net.Http.Json;
using System.Security.Claims;

namespace LiveSet.Sample.Client;

/// <summary>
/// Persists mutation intents and returns the Postgres txid of each write, for <c>ctx.WaitForTxAsync(txid)</c>.
/// Blazor Server implements it by calling the database directly (it is the server); WebAssembly calls the minimal API.
/// </summary>
public interface ITodoApi
{
    /// <param name="user">The user making the change. The HTTP implementation ignores it: the server takes the user
    /// from the auth cookie, never from the browser.</param>
    Task<ulong> AddAsync(ClaimsPrincipal user, AddTodoRequest request, CancellationToken cancellationToken);

    Task<ulong> SetDoneAsync(ClaimsPrincipal user, Guid id, bool done, CancellationToken cancellationToken);

    Task<ulong> DeleteAsync(ClaimsPrincipal user, Guid id, CancellationToken cancellationToken);
}

/// <summary>The WebAssembly side: calls the server's minimal API (same origin, so the auth cookie goes along).</summary>
public sealed class HttpTodoApi(HttpClient http) : ITodoApi
{
    public async Task<ulong> AddAsync(ClaimsPrincipal user, AddTodoRequest request, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("api/todos", request, AppJson.Default.AddTodoRequest, cancellationToken);
        return await ReadTxIdAsync(response, cancellationToken);
    }

    public async Task<ulong> SetDoneAsync(ClaimsPrincipal user, Guid id, bool done, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync($"api/todos/{id}/done", new SetDoneRequest(done), AppJson.Default.SetDoneRequest, cancellationToken);
        return await ReadTxIdAsync(response, cancellationToken);
    }

    public async Task<ulong> DeleteAsync(ClaimsPrincipal user, Guid id, CancellationToken cancellationToken)
    {
        using var response = await http.DeleteAsync($"api/todos/{id}", cancellationToken);
        return await ReadTxIdAsync(response, cancellationToken);
    }

    private static async Task<ulong> ReadTxIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync(AppJson.Default.MutationResult, cancellationToken)
            ?? throw new InvalidOperationException("The mutation API returned no txid.");
        return result.TxId;
    }
}
