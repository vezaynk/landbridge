using ElectricSql;
using ElectricSql.Tests;

namespace LiveSet.ElectricSql.Tests;

/// <summary>Repros for review findings (agent E). Each test fails against the current implementation.</summary>
public sealed class ReviewFindingsTests
{
    // FINDING 8 (security, LiveSourceRef contract "must not contain secrets", spec §8.3): ElectricSourceKey drops header
    // values but copies fixed query-parameter values and the Url's query string verbatim into the pool key. The key is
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
}
