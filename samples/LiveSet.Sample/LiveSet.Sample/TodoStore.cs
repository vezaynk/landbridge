using System.Globalization;
using System.Security.Claims;
using LiveSet.Sample.Client;
using Npgsql;

namespace LiveSet.Sample;

/// <summary>
/// Writes mutation intents to Postgres, scoped to the owner, and returns the write's txid (<c>pg_current_xact_id()</c>)
/// so the caller can await it on the shape (read-your-writes). Each write is one autocommitted statement.
/// </summary>
public sealed class TodoStore(NpgsqlDataSource db)
{
    public Task<ulong?> AddAsync(string owner, AddTodoRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(
            """
            INSERT INTO todos (id, owner_id, project_id, title) VALUES ($1, $2, $3, $4)
            RETURNING pg_current_xact_id()::text
            """,
            cancellationToken,
            request.Id, owner, (object?)request.ProjectId ?? DBNull.Value, request.Title);

    public Task<ulong?> SetDoneAsync(string owner, Guid id, bool done, CancellationToken cancellationToken) =>
        ExecuteAsync(
            "UPDATE todos SET done = $3 WHERE id = $1 AND owner_id = $2 RETURNING pg_current_xact_id()::text",
            cancellationToken,
            id, owner, done);

    public Task<ulong?> DeleteAsync(string owner, Guid id, CancellationToken cancellationToken) =>
        ExecuteAsync(
            "DELETE FROM todos WHERE id = $1 AND owner_id = $2 RETURNING pg_current_xact_id()::text",
            cancellationToken,
            id, owner);

    /// <returns>The txid, or <see langword="null"/> when no row of this owner matched.</returns>
    private async Task<ulong?> ExecuteAsync(string sql, CancellationToken cancellationToken, params object[] args)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var arg in args)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = arg });
        }

        return await command.ExecuteScalarAsync(cancellationToken) is string txid
            ? ulong.Parse(txid, CultureInfo.InvariantCulture)
            : null;
    }
}

/// <summary>Blazor Server's <see cref="ITodoApi"/>: the circuit runs on the server, so it writes directly.</summary>
public sealed class ServerTodoApi(TodoStore store) : ITodoApi
{
    public async Task<ulong> AddAsync(ClaimsPrincipal user, AddTodoRequest request, CancellationToken cancellationToken) =>
        await store.AddAsync(Owner(user), request, cancellationToken) ?? throw new InvalidOperationException("The todo was not added.");

    public async Task<ulong> SetDoneAsync(ClaimsPrincipal user, Guid id, bool done, CancellationToken cancellationToken) =>
        await store.SetDoneAsync(Owner(user), id, done, cancellationToken) ?? throw new KeyNotFoundException($"Todo {id} not found.");

    public async Task<ulong> DeleteAsync(ClaimsPrincipal user, Guid id, CancellationToken cancellationToken) =>
        await store.DeleteAsync(Owner(user), id, cancellationToken) ?? throw new KeyNotFoundException($"Todo {id} not found.");

    private static string Owner(ClaimsPrincipal user) =>
        AppTables.UserId(user) is { Length: > 0 } id ? id : throw new UnauthorizedAccessException("Not signed in.");
}
