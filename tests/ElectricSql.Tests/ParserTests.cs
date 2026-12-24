using System.Text.Json;
using System.Text.Json.Nodes;
using ElectricSql.Internal;

namespace ElectricSql.Tests;

public sealed class ParserTests
{
    private static readonly IReadOnlyDictionary<string, ColumnInfo> Schema = new Dictionary<string, ColumnInfo>
    {
        ["id"] = new() { Type = "int8", NotNull = true },
        ["enabled"] = new() { Type = "bool" },
        ["seen_at"] = new() { Type = "timestamptz" },
        ["meta"] = new() { Type = "jsonb" },
        ["scores"] = new() { Type = "int4", Dimensions = 1 },
        ["tags"] = new() { Type = "text", Dimensions = 1 },
        ["price"] = new() { Type = "numeric" },
        ["ratio"] = new() { Type = "float8" },
    };

    [Fact]
    public void ParsesPostgresTextValues_IntoTypedJson()
    {
        var parser = new MessageParser(new ShapeStreamOptions());
        var message = (ChangeMessage)parser.ParseMessage(
            """
            {"key":"k","headers":{"operation":"insert","txids":[42]},"value":{
              "id":"9007199254740993","enabled":"t","seen_at":"2024-05-01 10:11:12.5+02","meta":"{\"a\":1}",
              "scores":"{1,NULL,3}","tags":"{\"a b\",\"c\\\\\\\"d\",NULL}","price":"12.3400","ratio":"NaN"}}
            """,
            Schema)!;

        var v = message.Value;
        Assert.Equal(9007199254740993L, v["id"]!.GetValue<long>());
        Assert.True(v["enabled"]!.GetValue<bool>());
        Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 11, 12, 500, TimeSpan.FromHours(2)), v["seen_at"].Deserialize<DateTimeOffset>());
        Assert.Equal(1, v["meta"]!["a"]!.GetValue<int>());
        Assert.Equal("[1,null,3]", v["scores"]!.ToJsonString());
        Assert.Equal(["a b", "c\\\"d", null], v["tags"]!.AsArray().Select(n => n?.GetValue<string>()));
        Assert.Equal(12.34m, v["price"].Deserialize<decimal>());
        Assert.Equal("NaN", v["ratio"]!.GetValue<string>());
        Assert.Equal([42UL], message.Txids);
    }

    [Fact]
    public void NullInNotNullColumn_Throws()
    {
        var parser = new MessageParser(new ShapeStreamOptions());
        var error = Assert.Throws<ElectricParseException>(() =>
            parser.ParseMessage("""{"key":"k","headers":{"operation":"insert"},"value":{"id":null}}""", Schema));
        Assert.Equal("id", error.Column);
    }

    [Fact]
    public void CustomParsers_ColumnMapper_AndTransformer_Apply()
    {
        var parser = new MessageParser(new ShapeStreamOptions
        {
            Parsers = new Dictionary<string, PgValueParser> { ["bool"] = (value, _) => JsonValue.Create(value == "t" ? "yes" : "no") },
            ColumnMapper = ColumnMapper.SnakeCamel,
            Transformer = row =>
            {
                row["extra"] = 1;
                return row;
            },
        });

        var message = (ChangeMessage)parser.ParseMessage("""{"key":"k","headers":{"operation":"insert"},"value":{"seen_at":null,"enabled":"t"}}""", Schema)!;
        Assert.Equal("yes", message.Value["enabled"]!.GetValue<string>());
        Assert.True(message.Value.ContainsKey("seenAt"));
        Assert.Equal(1, message.Value["extra"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("2024-05-01 10:11:12+00", "2024-05-01T10:11:12+00:00")]
    [InlineData("2024-05-01 10:11:12.123456-03", "2024-05-01T10:11:12.123456-03:00")]
    [InlineData("2024-05-01 10:11:12+05:30", "2024-05-01T10:11:12+05:30")]
    [InlineData("infinity", "infinity")]
    [InlineData("0044-03-15 10:00:00+00 BC", "0044-03-15 10:00:00+00 BC")]
    public void ParsesTimestampsWithTimeZone(string input, string expected) =>
        Assert.Equal(expected, PgParsers.TimestampWithTimeZone(input, new ColumnInfo { Type = "timestamptz" }).Deserialize<string>());

    [Fact]
    public void ParsesTimestampsWithoutTimeZone() =>
        Assert.Equal("\"2024-05-01T10:11:12.5\"", PgParsers.Timestamp("2024-05-01 10:11:12.5", new ColumnInfo { Type = "timestamp" })!.ToJsonString());

    [Theory]
    [InlineData("{}", "[]")]
    [InlineData("{1,NULL,3}", "[\"1\",null,\"3\"]")]
    [InlineData("{{1,2},{3,4}}", "[[\"1\",\"2\"],[\"3\",\"4\"]]")]
    [InlineData("{\"NULL\",\"a,b\",\"{x}\"}", "[\"NULL\",\"a,b\",\"{x}\"]")]
    [InlineData("[0:1]={7,8}", "[\"7\",\"8\"]")]
    public void ParsesArrayLiterals(string input, string expectedJson) =>
        Assert.Equal(expectedJson, PgParsers.ParseArray(input, e => e is null ? null : JsonValue.Create(e)).ToJsonString());

    [Theory]
    [InlineData("{1,2")]
    [InlineData("1,2}")]
    [InlineData("{\"unterminated}")]
    public void MalformedArrayLiteral_Throws(string input) =>
        Assert.Throws<ElectricParseException>(() => PgParsers.ParseArray(input, e => JsonValue.Create(e)));

    [Theory]
    [InlineData("user_id", "userId")]
    [InlineData("_private_field_", "_privateField_")]
    [InlineData("created_at", "createdAt")]
    public void SnakeToCamel(string input, string expected) => Assert.Equal(expected, ColumnMapper.SnakeToCamel(input));

    [Theory]
    [InlineData("userId", "user_id")]
    [InlineData("HTMLParser", "html_parser")]
    [InlineData("createdAt", "created_at")]
    public void CamelToSnake(string input, string expected) => Assert.Equal(expected, ColumnMapper.CamelToSnake(input));

    [Fact]
    public void EncodeWhereClause_LeavesLiteralsKeywordsAndPlaceholders()
    {
        var encoded = ColumnMapper.EncodeWhereClause("userId = $1 AND \"quotedName\" IS NOT NULL OR note = 'userId'", ColumnMapper.SnakeCamel);
        Assert.Equal("user_id = $1 AND \"quotedName\" IS NOT NULL OR note = 'userId'", encoded);
    }
}
