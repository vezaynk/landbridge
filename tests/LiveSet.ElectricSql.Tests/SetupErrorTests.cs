using ElectricSql;
using ElectricSql.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.ElectricSql.Tests;

public sealed class SetupErrorTests
{
    [Fact]
    public async Task ShapeWithoutTheClient_NamesTheMissingCall()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, t => t.Electric(ShapeDefinition.ForTable<Row>("rows")));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>());
        Assert.Contains("AddElectricSql", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallsMeantForOtherConnectors_SayWhatToDo()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLiveSet()
            .AddTable<Row, int>(r => r.Id, t => t.Public().Electric(ShapeDefinition.ForTable<Row>("rows"))));
        Assert.Contains("can't be Public()", error.Message, StringComparison.Ordinal);

        var services = new ServiceCollection();
        services.AddElectricSql(o => o.BaseUri = new Uri("http://127.0.0.1:1"));
        services.AddLiveSet().AddTable<FakeRunnerRow, Guid>(r => r.Id, t => t.Electric(ShapeDefinition.ForTable("rows", typeInfo: TestElectricJsonContext.Default.FakeRunnerRow)));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();

        error = await Assert.ThrowsAsync<InvalidOperationException>(() => table.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("WaitForTxAsync(txid)", error.Message, StringComparison.Ordinal);
        error = Assert.Throws<InvalidOperationException>(() => table.WriteUpsert(new FakeRunnerRow(Guid.NewGuid(), "a", "idle", 0)));
        Assert.Contains("WaitForTxAsync(txid)", error.Message, StringComparison.Ordinal);
    }

    private sealed record Row(int Id);
}
