using LiveSet;
using LiveSet.Blazor;
using LiveSet.TodoMvc.Components;
using LiveSet.TodoMvc.Data;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<Routes>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// One local, in-memory table. There is no server and no storage: queries and optimistic mutations all run in the
// browser, and the todos last until the page is reloaded.
builder.Services.AddLiveSet()
    .AddBlazor()
    .AddTable<Todo, Guid>(todo => todo.Id, table => table.Local());

await builder.Build().RunAsync();
