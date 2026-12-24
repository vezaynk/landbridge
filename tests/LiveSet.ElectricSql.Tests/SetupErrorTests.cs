using ElectricSql;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.ElectricSql.Tests;

public sealed class SetupErrorTests
{
    [Fact]
    public async Task ShapeWithoutTheClient_NamesTheMissingCall()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, t => t.Shape(ShapeDefinition.ForTable<Row>("rows")));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>());
        Assert.Contains("AddElectricSql", error.Message, StringComparison.Ordinal);
    }

    private sealed record Row(int Id);
}
