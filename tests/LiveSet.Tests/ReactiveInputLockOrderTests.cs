using System.Reactive.Linq;

namespace LiveSet.Tests;

/// <summary>
/// Setting a query's reactive parameter on one thread while the source delivers rows on another must not deadlock. Every
/// step is counted, so a hang shows as a thread that stopped making progress.
/// </summary>
[Collection(nameof(ReactiveInputLockOrderTests))]
[CollectionDefinition(nameof(ReactiveInputLockOrderTests), DisableParallelization = true)] // keeps two threads busy: don't starve timing-sensitive tests
public sealed class ReactiveInputLockOrderTests
{
    [Theory]
    [InlineData("eager", false)]
    [InlineData("eager+index", false)]
    [InlineData("on-demand", false)]
    [InlineData("eager", true)]
    [InlineData("eager+index", true)]
    [InlineData("on-demand", true)]
    public void Parameters_can_change_while_rows_arrive(string table, bool secondParameterFromAnotherTable)
    {
        var host = Host.Create(t =>
        {
            if (table == "eager+index")
            {
                t.AddIndex(x => x.ProjectId);
            }
            else if (table == "on-demand")
            {
                t.OnDemand();
            }
        });
        var scope = host.CreateScope();
        host.Projects.Default.Reset([new Project(1, "0")]);
        host.Todos.Default.Reset(Enumerable.Range(0, 200).Select(i => new Todo(i, "t", ProjectId: i % 5, Value: i % 10)));
        var tab = new ReactiveVar<int>(0);
        var query = secondParameterFromAnotherTable
            ? scope.Todos.Where((tab, scope.Projects.Watch(1).Select(p => p.HasValue ? int.Parse(p.Value.Name, System.Globalization.CultureInfo.InvariantCulture) : 0)), (t, p, min) => t.ProjectId == p && t.Value >= min)
            : scope.Todos.Where(t => t.ProjectId == tab.Value);
        var subscription = query.Subscribe(_ => { });

        const int Steps = 400;
        var switches = 0;
        var batches = 0;
        var ui = new Thread(() =>
        {
            for (var i = 0; i < Steps; i++)
            {
                tab.Value = (i + 1) % 5;
                Interlocked.Increment(ref switches);
                Thread.Sleep(1);
            }
        })
        { IsBackground = true };
        var source = new Thread(() =>
        {
            for (var i = 0; i < Steps; i++)
            {
                host.Todos.Default.Upsert(new Todo(i % 200, $"u{i}", ProjectId: i % 5, Value: i % 10));
                host.Projects.Default.Upsert(new Project(1, (i % 9).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                Interlocked.Increment(ref batches);
                Thread.Sleep(1);
            }
        })
        { IsBackground = true };
        ui.Start();
        source.Start();

        // Don't dispose anything after a hang: that would block the test run on the same locks.
        var finished = ui.Join(TimeSpan.FromSeconds(20)) && source.Join(TimeSpan.FromSeconds(20));
        Assert.True(finished, $"Deadlock after {Volatile.Read(ref switches)} parameter changes and {Volatile.Read(ref batches)} batches.");

        subscription.Dispose();
        scope.Dispose();
        host.Dispose();
    }
}
