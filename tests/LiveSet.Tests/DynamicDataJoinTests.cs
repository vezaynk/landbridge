using DynamicData;

namespace LiveSet.Tests;

/// <summary>
/// Pins the DynamicData 9.5.0 join behaviour the spec's §7.3 patterns rely on. <c>RightJoin</c> mis-handles a parent with
/// several children: a parent rename or delete reaches only one of them. <c>RightJoinMany</c> + <c>TransformMany</c> is correct.
/// </summary>
public sealed class DynamicDataJoinTests
{
    [Theory(Skip = "DynamicData 9.5.0 bug: RightJoin updates only one child when a parent with several children changes.")]
    [InlineData(false)]
    [InlineData(true)]
    public void RightJoin_ParentChange_ReachesEveryChild(bool rename)
    {
        using var projects = new SourceCache<Project, int>(p => p.Id);
        using var todos = new SourceCache<Todo, int>(t => t.Id);
        using var joined = projects.Connect()
            .RightJoin(todos.Connect(), t => t.ProjectId, (key, project, todo) => (todo.Id, Name: project.HasValue ? project.Value.Name : null))
            .AsObservableCache();
        projects.AddOrUpdate(new Project(1, "One"));
        todos.AddOrUpdate(new Todo(1, "a", ProjectId: 1));
        todos.AddOrUpdate(new Todo(2, "b", ProjectId: 1));

        if (rename)
        {
            projects.AddOrUpdate(new Project(1, "Two"));
        }
        else
        {
            projects.RemoveKey(1);
        }

        Assert.All(joined.Items, i => Assert.Equal(rename ? "Two" : null, i.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RightJoinMany_TransformMany_ParentChange_ReachesEveryChild(bool rename)
    {
        using var projects = new SourceCache<Project, int>(p => p.Id);
        using var todos = new SourceCache<Todo, int>(t => t.Id);
        using var joined = projects.Connect()
            .RightJoinMany(todos.Connect(), t => t.ProjectId, (key, project, group) => (Name: project.HasValue ? project.Value.Name : null, Group: group))
            .TransformMany(g => g.Group.Items.Select(t => (t.Id, t.Title, g.Name)), x => x.Id)
            .AsObservableCache();
        projects.AddOrUpdate(new Project(1, "One"));
        todos.AddOrUpdate(new Todo(1, "a", ProjectId: 1));
        todos.AddOrUpdate(new Todo(2, "b", ProjectId: 1));
        todos.AddOrUpdate(new Todo(3, "c", ProjectId: 2));
        todos.AddOrUpdate(new Todo(2, "b2", ProjectId: 1));

        if (rename)
        {
            projects.AddOrUpdate(new Project(1, "Two"));
        }
        else
        {
            projects.RemoveKey(1);
        }

        Assert.Equal([(1, "a", rename ? "Two" : null), (2, "b2", rename ? "Two" : null), (3, "c", null)], joined.Items.OrderBy(i => i.Id));
    }
}
