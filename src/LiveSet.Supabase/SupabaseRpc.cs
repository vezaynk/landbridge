using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Supabase;

/// <summary>
/// Calls Postgres functions through PostgREST as the scope's user. A function runs in one transaction, so it is how to
/// save changes that must succeed or fail together: call it from <c>OnBatch</c> or from a multi-table transaction.
/// </summary>
public sealed class SupabaseRpc
{
    private readonly SupabaseSession _session;

    internal SupabaseRpc(SupabaseSession session) => _session = session;

    /// <summary>Calls <paramref name="function"/> and ignores what it returns.</summary>
    /// <param name="function">The function's name.</param>
    /// <param name="arguments">An object whose JSON properties are the function's parameters.</param>
    /// <param name="argumentsInfo">Its JSON contract.</param>
    /// <param name="schema">The function's schema. Default <c>public</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="SupabaseException">The function or PostgREST answered with an error.</exception>
    public async Task CallAsync<TArguments>(
        string function, TArguments arguments, JsonTypeInfo<TArguments> argumentsInfo, string schema = "public", CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(function, arguments, argumentsInfo, schema, "return=minimal", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Calls <paramref name="function"/> and returns its result, for example the rows it changed.</summary>
    /// <param name="function">The function's name.</param>
    /// <param name="arguments">An object whose JSON properties are the function's parameters.</param>
    /// <param name="argumentsInfo">Its JSON contract.</param>
    /// <param name="resultInfo">The JSON contract of the result.</param>
    /// <param name="schema">The function's schema. Default <c>public</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="SupabaseException">The function or PostgREST answered with an error.</exception>
    public async Task<TResult?> CallAsync<TArguments, TResult>(
        string function,
        TArguments arguments,
        JsonTypeInfo<TArguments> argumentsInfo,
        JsonTypeInfo<TResult> resultInfo,
        string schema = "public",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resultInfo);
        using var response = await SendAsync(function, arguments, argumentsInfo, schema, null, cancellationToken).ConfigureAwait(false);
        return response.Rows is { } json ? json.RootElement.Deserialize(resultInfo) : default;
    }

    private async Task<PostgrestClient.Response> SendAsync<TArguments>(
        string function, TArguments arguments, JsonTypeInfo<TArguments> argumentsInfo, string schema, string? prefer, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(function);
        ArgumentNullException.ThrowIfNull(argumentsInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        var body = JsonSerializer.SerializeToUtf8Bytes(arguments, argumentsInfo);
        var token = await _session.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _session.Rest.SendAsync(
            HttpMethod.Post, "rpc/" + Uri.EscapeDataString(function), string.Empty, schema, token, prefer, body, cancellationToken).ConfigureAwait(false);
    }
}
