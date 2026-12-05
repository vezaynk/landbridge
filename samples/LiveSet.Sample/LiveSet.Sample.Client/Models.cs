using System.Text.Json.Serialization;

namespace LiveSet.Sample.Client;

/// <summary>A row of the <c>projects</c> table, synced by a fixed shape shared by every user.</summary>
public sealed record Project(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name);

/// <summary>A row of the <c>todos</c> table, synced by a per-user shape (<c>owner_id = $1</c>).</summary>
public sealed record Todo(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("owner_id")] string OwnerId,
    [property: JsonPropertyName("project_id")] Guid? ProjectId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("done")] bool Done,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

/// <summary>What the page renders: a todo joined to its project's name (spec §7.3), plus whether it is pending.</summary>
public sealed record TodoView(Todo Todo, string? ProjectName, bool IsPending)
{
    public static IComparer<TodoView> Order { get; } = Comparer<TodoView>.Create((a, b) =>
    {
        var byDone = a.Todo.Done.CompareTo(b.Todo.Done);
        return byDone != 0 ? byDone : a.Todo.CreatedAt.CompareTo(b.Todo.CreatedAt);
    });
}

/// <summary>Body of <c>POST /api/todos</c>.</summary>
public sealed record AddTodoRequest(Guid Id, string Title, Guid? ProjectId);

/// <summary>Body of <c>POST /api/todos/{id}/done</c>.</summary>
public sealed record SetDoneRequest(bool Done);

/// <summary>Every mutation endpoint returns the Postgres transaction id of its write (<c>pg_current_xact_id()</c>).</summary>
public sealed record MutationResult(ulong TxId);

/// <summary>Source-generated JSON contracts: Electric rows, prerender seeds and the mutation API. No reflection.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(Todo))]
[JsonSerializable(typeof(AddTodoRequest))]
[JsonSerializable(typeof(SetDoneRequest))]
[JsonSerializable(typeof(MutationResult))]
public sealed partial class AppJson : JsonSerializerContext;
