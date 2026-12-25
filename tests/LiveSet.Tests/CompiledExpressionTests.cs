using System.Linq.Expressions;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>Filters and sorts are compiled once per shape and shared by all users.</summary>
public sealed class CompiledExpressionTests
{
    private sealed record Item(int Id, string Text, int? Parent = null);

    private static (Func<Item, object?[], bool> Code, object?[] Constants) Get(Expression<Func<Item, bool>> filter)
    {
        var code = CompiledExpressions<Func<Item, object?[], bool>>.Get(filter.Body, [filter.Parameters[0]], out var constants);
        return (code, constants);
    }

    private static Expression<Func<Item, bool>> OwnedBy(string text, int id) => t => t.Text == text && t.Id > id;

    [Fact]
    public void OneShape_IsCompiledOnce_AndEachCallerKeepsItsValues()
    {
        var (first, a) = Get(OwnedBy("a", 1));
        var (second, b) = Get(OwnedBy("b", 5));

        Assert.Same(first, second);
        Assert.True(first(new Item(2, "a"), a));
        Assert.False(first(new Item(2, "a"), b));
        Assert.True(second(new Item(6, "b"), b));
    }

    /// <summary>The cache lives as long as the app, so it must not keep a user's values alive.</summary>
    [Fact]
    public void TheCompiledCode_HoldsNoValues()
    {
        var captured = Compile();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(captured.TryGetTarget(out _));

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference<Item> Compile()
        {
            var selected = new Item(7, "selected");
            var (code, constants) = Get(t => t.Id == selected.Id && t.Text != "TheCompiledCode_HoldsNoValues");
            Assert.True(code(new Item(7, "x"), constants));
            return new(selected);
        }
    }

    public static TheoryData<string, Expression<Func<Item2, bool>>, Expression<Func<Item2, bool>>> Different()
    {
        var x = 1;
        var other = new Item2(1, "a", 2);
        return new()
        {
            { "operator", t => t.Id > x, t => t.Id >= x },
            { "member", t => t.Id == x, t => t.Rank == x },
            { "method", t => t.Text.StartsWith("a"), t => t.Text.EndsWith("a") },
            { "overload", t => t.Text.StartsWith("a"), t => t.Text.StartsWith('a') },
            { "row or captured row", t => t.Id == other.Rank, t => other.Id == t.Rank },
            { "order of operands", t => t.Id > t.Rank, t => t.Rank > t.Id },
            { "number of items", t => new[] { 1, 2 }.Contains(t.Id), t => new[] { 1, 2, 3 }.Contains(t.Id) },
            { "type test", t => (object)t.Text is string, t => (object)t.Text is Item2 },
            { "grouping", t => (t.Id == 1 || t.Id == 2) && t.Rank == 3, t => t.Id == 1 || (t.Id == 2 && t.Rank == 3) },
            { "inner parameter", t => t.Text.Any(a => t.Text.Any(b => a == 'x')), t => t.Text.Any(a => t.Text.Any(b => b == 'x')) },
        };
    }

    public sealed record Item2(int Id, string Text, int Rank);

    [Theory]
    [MemberData(nameof(Different))]
    public void DifferentShapes_AreNotMixedUp(string what, Expression<Func<Item2, bool>> left, Expression<Func<Item2, bool>> right)
    {
        Assert.NotEqual(Shape(left), Shape(right));
        Assert.Equal(Shape(left), Shape(left));
        foreach (var filter in new[] { left, right })
        {
            var expected = filter.Compile();
            var code = CompiledExpressions<Func<Item2, object?[], bool>>.Get(filter.Body, [filter.Parameters[0]], out var constants);
            foreach (var row in new Item2[] { new(1, "ab", 2), new(2, "xa", 1), new(3, "a", 3), new(0, "x", 0) })
            {
                Assert.True(expected(row) == code(row, constants), $"{what}: {filter} for {row}");
            }
        }
    }

    private static ExpressionShape Shape(LambdaExpression filter)
    {
        var shape = ExpressionShape.TryCreate(filter.Body, [filter.Parameters[0]], out _);
        Assert.NotNull(shape);
        return shape;
    }

    [Fact]
    public void NullsAndNullableConstants_Work()
    {
        int? parent = null;
        string? text = null;
        var (code, constants) = Get(t => t.Parent == parent && t.Parent == null && t.Text != text);
        Assert.True(code(new Item(1, "a"), constants));
        Assert.False(code(new Item(1, "a", 4), constants));
    }

    /// <summary>An expression with a rare kind of node is compiled each time, as before.</summary>
    [Fact]
    public void AnUnknownNode_StillWorks()
    {
        var x = 3;
        Expression<Func<Item, bool>> filter = t => new Item(t.Id, "a") { Parent = x }.Parent == t.Id;
        Assert.Null(ExpressionShape.TryCreate(filter.Body, [filter.Parameters[0]], out _));
        var (code, constants) = Get(filter);
        Assert.True(code(new Item(3, "b"), constants));
        Assert.False(code(new Item(4, "b"), constants));
    }

    private sealed record Wide(int Id);

    [Fact]
    public void ShapesWithoutEnd_DontFillTheMemory()
    {
        var t = Expression.Parameter(typeof(Wide));
        var id = Expression.Property(t, nameof(Wide.Id));
        var capacity = CompiledExpressions<Func<Wide, object?[], bool>>.Capacity;
        for (var i = 0; i < capacity + 50; i++)
        {
            // Each number is another row of operators.
            Expression body = Expression.Equal(id, Expression.Constant(1));
            for (var bits = i; bits > 0; bits >>= 1)
            {
                var next = Expression.Equal(id, Expression.Constant(bits));
                body = bits % 2 == 0 ? Expression.OrElse(body, next) : Expression.AndAlso(next, body);
            }

            var code = CompiledExpressions<Func<Wide, object?[], bool>>.Get(body, [t], out var constants);
            _ = code(new Wide(1), constants);
        }

        Assert.Equal(capacity, CompiledExpressions<Func<Wide, object?[], bool>>.Count);
    }

    [Fact]
    public async Task ManyUsersAtOnce_EachGetTheirOwnRows()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local(Enumerable.Range(0, 100).Select(i => new Todo(i, "t" + (i % 10)))));
        await using var root = services.BuildServiceProvider();
        await Parallel.ForAsync(0, 200, (user, _) =>
        {
            using var scope = root.CreateScope();
            var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var mine = " T" + (user % 10);
            using var rows = todos.Query().Where(t => t.Title == mine.Trim().ToLowerInvariant() && t.Id >= user % 7).AsObservableCache();
            Assert.Equal(Enumerable.Range(0, 100).Where(i => i % 10 == user % 10 && i >= user % 7), rows.Keys.Order());
            return ValueTask.CompletedTask;
        });
    }
}
