namespace LiveSet.TodoMvc.Client.Data;

/// <summary>A todo as the UI sees it: an immutable LiveSet row. TodoMVC's keys are <c>id</c>, <c>title</c>, <c>completed</c>.</summary>
public sealed record Todo(Guid Id, string Title, bool Completed, DateTimeOffset CreatedAt)
{
    /// <summary>Oldest first, like every TodoMVC app (new todos are appended).</summary>
    public static IComparer<Todo> Order { get; } = Comparer<Todo>.Create((a, b) =>
    {
        var byTime = a.CreatedAt.CompareTo(b.CreatedAt);
        return byTime != 0 ? byTime : a.Id.CompareTo(b.Id);
    });
}
