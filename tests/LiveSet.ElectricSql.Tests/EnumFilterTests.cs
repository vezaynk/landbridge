using System.Text.Json.Serialization;

namespace LiveSet.ElectricSql.Tests;

/// <summary>An enum filter is sent the way the row's JSON contract stores the column: by name or by number.</summary>
public sealed partial class EnumFilterTests
{
    public enum Status
    {
        Open,
        Paid,
    }

    public sealed record Invoice(
        int Id,
        [property: JsonConverter(typeof(JsonStringEnumConverter<Status>))] Status ByName,
        Status ByNumber,
        [property: JsonConverter(typeof(JsonStringEnumConverter<Status>))] Status Mapped);

    [JsonSerializable(typeof(Invoice))]
    public sealed partial class InvoiceJson : JsonSerializerContext;

    private static readonly LiveColumnResolver<Invoice> Resolver = new(
        typeof(Invoice).GetProperties(),
        new Dictionary<string, string>(StringComparer.Ordinal) { [nameof(Invoice.Mapped)] = "invoice_status" },
        InvoiceJson.Default.Invoice);

    private static readonly ElectricEnumFormatter Enums = new(InvoiceJson.Default.Invoice, Resolver.ToJsonName);

    [Theory]
    [InlineData(nameof(Invoice.ByName), "Paid")]
    [InlineData(nameof(Invoice.ByNumber), "1")]
    [InlineData("invoice_status", "Paid")]
    public void Equality_sends_the_value_as_the_column_stores_it(string column, string expected)
    {
        var (_, exact, parameters) = ElectricSubsetTranslator.TranslateCore(new LiveSubset(LiveWhereNode.Compare(column, LiveComparisonOperator.Equal, Status.Paid)), Enums);
        Assert.True(exact);
        Assert.Equal([expected], parameters.Params);

        var (_, _, any) = ElectricSubsetTranslator.TranslateCore(new LiveSubset(LiveWhereNode.In(column, [Status.Paid, Status.Open])), Enums);
        Assert.Contains(expected, Assert.Single(any.Params!), StringComparison.Ordinal);
    }

    [Fact]
    public void Ordering_comparisons_on_names_stay_on_the_client()
    {
        var (_, exact, parameters) = ElectricSubsetTranslator.TranslateCore(new LiveSubset(LiveWhereNode.Compare(nameof(Invoice.ByName), LiveComparisonOperator.GreaterThan, Status.Open)), Enums);
        Assert.False(exact);
        Assert.Null(parameters.WhereExpr);

        var (_, exactNumber, byNumber) = ElectricSubsetTranslator.TranslateCore(new LiveSubset(LiveWhereNode.Compare(nameof(Invoice.ByNumber), LiveComparisonOperator.GreaterThan, Status.Open)), Enums);
        Assert.True(exactNumber);
        Assert.Equal(["0"], byNumber.Params);
    }
}
