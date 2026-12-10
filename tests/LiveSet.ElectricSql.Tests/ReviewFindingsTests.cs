using ElectricSql;
using ElectricSql.Tests;

namespace LiveSet.ElectricSql.Tests;

/// <summary>Repros for review findings (agent E). Each test fails against the current implementation.</summary>
public sealed class ReviewFindingsTests
{
    // FINDING 8 (security, LiveSourceRef contract "must not contain secrets", spec §8.3): ElectricSourceKey drops header
    // values but copies fixed query-parameter values and the Url's query string verbatim into the source key. The key is
    // written into every prerender seed ("source"), which for WebAssembly/Auto is embedded unprotected in the HTML. A
    // fixed shape authenticating with ?token=/api_key=/access_token= (names ElectricSql itself redacts as secrets) or a
    // Url carrying ?secret= ships the credential to the browser.
    [Fact]
    public void Key_MustNotContainSecretQueryValues()
    {
        var options = new ShapeStreamOptions
        {
            Url = new Uri("https://electric.example/v1/shape?source_id=src&secret=URL-SECRET"),
            Table = "runners",
            Params = new Dictionary<string, RequestValue> { ["api_key"] = "PARAM-SECRET", ["token"] = "TOKEN-SECRET" },
        };
        var shape = ShapeDefinition.Create(options, TestElectricJsonContext.Default.FakeRunnerRow);

        // The fixed-shape overload (allowDynamicValues: true) builds its key the same way.
        var key = ElectricSourceKey.Create<FakeRunnerRow, Guid>(shape, allowDynamicValues: true).Key;

        Assert.DoesNotContain("URL-SECRET", key, StringComparison.Ordinal);
        Assert.DoesNotContain("PARAM-SECRET", key, StringComparison.Ordinal);
        Assert.DoesNotContain("TOKEN-SECRET", key, StringComparison.Ordinal);
    }

    // Cursor (PR #393, ElectricSourceKey.cs:84): a relative URL's userinfo was copied into the source key.
    [Theory]
    [InlineData("//user:URL-SECRET@electric.example/v1/shape?secret=QUERY-SECRET", "electric.example/v1/shape")]
    [InlineData("//URL-SECRET@electric.example", "electric.example")]
    [InlineData("/v1/shape?secret=QUERY-SECRET", "/v1/shape")]
    public void Key_MustNotContainUserInfoOfARelativeUrl(string url, string kept)
    {
        var options = new ShapeStreamOptions { Url = new Uri(url, UriKind.Relative), Table = "runners" };
        var key = ElectricSourceKey.Create<FakeRunnerRow, Guid>(ShapeDefinition.Create(options, TestElectricJsonContext.Default.FakeRunnerRow), allowDynamicValues: true).Key;

        Assert.DoesNotContain("URL-SECRET", key, StringComparison.Ordinal);
        Assert.DoesNotContain("QUERY-SECRET", key, StringComparison.Ordinal);
        Assert.Contains(Uri.EscapeDataString(kept), key, StringComparison.Ordinal);
    }
}
