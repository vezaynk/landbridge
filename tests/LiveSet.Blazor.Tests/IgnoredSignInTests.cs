using Bunit;
using LiveSet.Testing;
using LiveSet.Tests;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveSet.Blazor.Tests;

public sealed class IgnoredSignInTests
{
    [Theory]
    [InlineData("ada", false, true)]
    [InlineData("ada", true, false)]
    [InlineData(null, false, false)]
    public async Task SignedInUserWithoutAddBlazor_IsLoggedOnce(string? user, bool addBlazor, bool expected)
    {
        await using var ctx = new BunitContext();
        var log = new LogCapture();
        ctx.Services.AddLogging(b => b.AddProvider(log));
        ctx.Services.AddScoped<AuthenticationStateProvider>(_ => new ManualAuthStateProvider(Task.FromResult(ManualAuthStateProvider.State(user))));
        var builder = ctx.Services.AddLiveSet();
        if (addBlazor)
        {
            builder.AddBlazor();
        }

        builder.AddTable<Row, int>(r => r.Id, t => t.Local([new Row(1, "a")]));

        ctx.Render<Page>();
        ctx.Render<Page>();

        if (expected)
        {
            Assert.Contains("AddBlazor()", (await log.NextAsync()).Message, StringComparison.Ordinal);
        }

        await log.AssertNoMoreAsync();
    }

    private sealed class Page : LiveComponentBase
    {
        [Inject]
        private ILiveTable<Row, int> Rows { get; set; } = default!;

        protected override void OnInitialized() => LiveQuery(Rows);
    }
}
