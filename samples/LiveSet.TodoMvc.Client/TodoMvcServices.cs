using LiveSet.Blazor;
using LiveSet.TodoMvc.Client.Data;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.TodoMvc.Client;

/// <summary>The app's LiveSet setup, shared by the server host and the WebAssembly client.</summary>
public static class TodoMvcServices
{
    /// <summary>
    /// One local, in-memory table. Its source is scoped, so the todos belong to one Server circuit or one WebAssembly
    /// app (one tab either way) and last until the page is reloaded. Nothing is stored, so there is nothing to hand over
    /// when Auto mode moves from Server to WebAssembly between visits.
    /// </summary>
    public static IServiceCollection AddTodoMvc(this IServiceCollection services)
    {
        services.AddLiveSet()
            .AddBlazor()
            .AddTable<Todo, Guid>(todo => todo.Id, table => table.Local());
        return services;
    }
}
