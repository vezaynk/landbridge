using LiveSet.TodoMvc.Client;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.Services.AddTodoMvc();
await builder.Build().RunAsync();
