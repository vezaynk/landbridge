namespace LiveSet.TodoMvc.Client.Data;

/// <summary>The three TodoMVC routes: <c>/</c>, <c>/active</c>, <c>/completed</c>.</summary>
public enum TodoFilter
{
    All,
    Active,
    Completed,
}

public static class TodoFilterExtensions
{
    /// <summary>The filter for a route segment; anything unknown shows all todos.</summary>
    public static TodoFilter FromRoute(string? segment) => segment?.ToLowerInvariant() switch
    {
        "active" => TodoFilter.Active,
        "completed" => TodoFilter.Completed,
        _ => TodoFilter.All,
    };

    public static bool Includes(this TodoFilter filter, Todo todo) => filter switch
    {
        TodoFilter.Active => !todo.Completed,
        TodoFilter.Completed => todo.Completed,
        _ => true,
    };
}
