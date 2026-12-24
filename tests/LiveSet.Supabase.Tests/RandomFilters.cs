using LiveSet.Postgrest;
using static LiveSet.LiveWhereNode;

namespace LiveSet.Supabase.Tests;

internal enum Kind
{
    Low,
    High,
}

internal sealed record FilterRow(int Id, string? Name, int? Rank, bool Done, DateTimeOffset At, Kind Kind, Guid Code, decimal Price);

/// <summary>Rows and filters with everything in them that a translation can get wrong.</summary>
internal sealed class RandomFilters
{
    private static readonly string?[] s_names =
        [null, "", "a", "A", "ab", "a*b", "axb", "a%b", "a_b", "a\\b", "\"q\"", "x,y", "(z)", "é", "É", "null", " a ", "{a}", "a.b", "not.and", "ǆ", "50%"];
    private static readonly int?[] s_ranks = [null, -1, 0, 1, 2, 10];
    private static readonly decimal[] s_prices = [0m, 0.1m, 1.50m, -3m];
    private static readonly DateTimeOffset s_noon = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly LiveColumnResolver<FilterRow> s_columns = new(typeof(FilterRow).GetProperties(), null, TestJson.Default.FilterRow);
    private readonly Random _random;

    public RandomFilters(int seed)
    {
        _random = new Random(seed);
        Rows =
        [
            .. Enumerable.Range(0, 150).Select(i => new FilterRow(
                i, Pick(s_names), Pick(s_ranks), _random.Next(2) == 0, s_noon.AddTicks(_random.Next(4) * 10), (Kind)_random.Next(2), Code(), Pick(s_prices))),
        ];
    }

    public IReadOnlyList<FilterRow> Rows { get; }

    public LiveWhereNode Next() => Node(3);

    /// <summary>The server returned every row the filter matches in .NET, and no other if the translation is called exact.</summary>
    public void AssertCovers(LiveWhereNode node, PostgrestFilter.Rendered filter, IReadOnlyList<int> actual)
    {
        var expected = Rows.Where(r => LiveSubsetEvaluator.EvaluateNode(r, node, s_columns)).Select(r => r.Id).ToList();
        Assert.True(!expected.Except(actual).Any(), $"{node}\n{filter.Text}\nmisses {string.Join(',', expected.Except(actual))}");
        Assert.True(!filter.IsExact || expected.SequenceEqual(actual.Order()), $"{node}\n{filter.Text}\nis not exact: {string.Join(',', actual.Except(expected))}");
    }

    private T Pick<T>(T[] values) => values[_random.Next(values.Length)];

    private Guid Code() => new(_random.Next(3), 0, 0, new byte[8]);

    private LiveWhereNode Node(int depth) => (depth == 0 ? 0 : _random.Next(6)) switch
    {
        1 => And(Node(depth - 1), Node(depth - 1), Node(depth - 1)) ?? new LiveWhereConstant(true),
        2 => Or(Node(depth - 1), Node(depth - 1)) ?? new LiveWhereConstant(true),
        3 => Not(Node(depth - 1)),
        _ => Leaf(),
    };

    private LiveWhereNode Leaf()
    {
        var op = (LiveComparisonOperator)_random.Next(6);
        return _random.Next(9) switch
        {
            0 => Compare("name", _random.Next(2) == 0 ? LiveComparisonOperator.Equal : LiveComparisonOperator.NotEqual, Pick(s_names)),
            1 => Compare("rank", op, Pick(s_ranks)),
            2 => Compare("done", LiveComparisonOperator.Equal, _random.Next(2) == 0, false),
            3 => Compare("at", op, s_noon.AddTicks(_random.Next(40)), false),
            4 => Compare("code", LiveComparisonOperator.Equal, Code(), false),
            5 => Compare("price", op, Pick(s_prices), false),
            6 => _random.Next(2) == 0 ? IsNull("name") : IsNotNull("rank"),
            7 => In("name", Enumerable.Range(0, _random.Next(3)).Select(_ => (object)(Pick(s_names) ?? "z"))),
            _ => StringMatch("name", (LiveStringOperator)_random.Next(4), Pick(s_names) ?? "a", _random.Next(3) switch
            {
                0 => StringComparison.OrdinalIgnoreCase,
                1 => StringComparison.CurrentCulture,
                _ => StringComparison.Ordinal,
            }),
        };
    }
}
