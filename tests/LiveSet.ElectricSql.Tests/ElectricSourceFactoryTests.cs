using System.Security.Claims;
using ElectricSql;
using ElectricSql.Tests;

namespace LiveSet.ElectricSql.Tests;

/// <summary>Source keys, user-dependent resolution and seeds (spec §4.1, §8.3, §9.3).</summary>
public sealed class ElectricSourceFactoryTests
{
    private static ShapeDefinition<FakeRunnerRow> OwnedBy(string user) =>
        ShapeDefinition.ForTable("runners", "owner_id = $1", [user], TestElectricJsonContext.Default.FakeRunnerRow);

    private static ClaimsPrincipal User(string? sub) =>
        sub is null ? new ClaimsPrincipal(new ClaimsIdentity()) : new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", sub)], "test"));

    private static LiveSourceRequest Request(string? sub) => new(new LiveContext(User(sub)));

    [Fact]
    public void Key_IsEqualForValueEqualOptions_AndDiffersForAnyShapeDifference()
    {
        var a = new ShapeStreamOptions { Table = "runners", Where = "owner_id = $1", WhereParams = ["u1"], Columns = ["id", "label"] };
        var b = new ShapeStreamOptions { Table = "runners", Where = "owner_id = $1", WhereParams = new List<string> { "u1" }, Columns = new[] { "id", "label" } };
        Assert.Equal(a, b);
        Assert.Equal(Key(a), Key(b));

        ShapeStreamOptions[] variants =
        [
            a with { WhereParams = ["u2"] },
            a with { WhereParams = ["u1", ""] },
            a with { WhereParams = null },
            a with { Where = "owner_id = $2" },
            a with { Table = "todos" },
            a with { Columns = ["id"] },
            a with { Columns = null },
            a with { Replica = Replica.Full },
            a with { Log = LogMode.ChangesOnly },
            a with { Url = new Uri("http://electric.internal/v1/shape") },
            a with { Params = new Dictionary<string, RequestValue> { ["tenant"] = "t1" } },
            a with { Params = new Dictionary<string, RequestValue> { ["tenant"] = "t2" } },
            a with { Live = false },
            a with { LiveSse = true },
            a with { LiveRequestTimeout = TimeSpan.FromSeconds(10) },
        ];
        var keys = variants.Select(Key).Prepend(Key(a)).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(variants, v => Assert.NotEqual(a, v));
    }

    [Fact]
    public void Key_CannotBeForgedByEmbeddingSeparatorsInValues()
    {
        var a = new ShapeStreamOptions { Table = "t", Where = "x = $1", WhereParams = ["a,b"] };
        var b = new ShapeStreamOptions { Table = "t", Where = "x = $1", WhereParams = ["a", "b"] };
        var c = new ShapeStreamOptions { Table = "t&where=y", Where = "x = $1" };
        var d = new ShapeStreamOptions { Table = "t", Where = "y&where=x = $1" };
        Assert.Equal(4, new[] { Key(a), Key(b), Key(c), Key(d) }.Distinct().Count());
    }

    [Fact]
    public void Key_NeverContainsHeaderValues_ButHeaderNamesCount()
    {
        const string secret = "Bearer s3cr3t-token";
        var withHeader = new ShapeStreamOptions { Table = "runners", Headers = new Dictionary<string, RequestValue> { ["Authorization"] = secret } };
        var key = Key(withHeader);

        Assert.DoesNotContain("s3cr3t", key, StringComparison.Ordinal);
        Assert.Contains("authorization", key, StringComparison.Ordinal);
        Assert.NotEqual(Key(new ShapeStreamOptions { Table = "runners" }), key);
        Assert.Equal(key, Key(withHeader with { Headers = new Dictionary<string, RequestValue> { ["AUTHORIZATION"] = "other" } }));
    }

    [Fact]
    public void Key_HashesNonSecretQueryValues_AndOmitsCredentialValues()
    {
        var baseOptions = new ShapeStreamOptions { Table = "runners", Url = new Uri("https://electric.example/v1/shape?source_id=a") };
        var key = Key(baseOptions);
        Assert.DoesNotContain("source_id=a", key, StringComparison.Ordinal);
        Assert.Contains("source_id", key, StringComparison.Ordinal);
        Assert.NotEqual(key, Key(baseOptions with { Url = new Uri("https://electric.example/v1/shape?source_id=b") }));
        Assert.NotEqual(key, Key(baseOptions with { Url = new Uri("https://electric.example/v1/shape") }));
        Assert.Equal(key, Key(baseOptions with { Url = new Uri("https://electric.example/v1/shape?source_id=a") }));

        // Credential names keep only the name: different secrets are the same shape.
        var t1 = Key(baseOptions with { Params = new Dictionary<string, RequestValue> { ["token"] = "one" } });
        var t2 = Key(baseOptions with { Params = new Dictionary<string, RequestValue> { ["token"] = "two" } });
        Assert.Equal(t1, t2);
        Assert.Contains("token:!", t1, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_IsStable_AcrossCalls_AndIncludesTheTableTypes()
    {
        var shape = OwnedBy("u1");
        var key = ElectricSourceKey.For<FakeRunnerRow, Guid>(shape).Key;
        Assert.Equal(
            "electric:v1:ElectricSql.Tests.FakeRunnerRow:System.Guid:table=runners&where=owner_id%20%3D%20%241&params=[u1]",
            key);
        Assert.NotEqual(key, ElectricSourceKey.For<FakeRunnerRow, string>(shape).Key);
    }

    [Fact]
    public void UserDependentShapes_RejectDynamicRequestValues()
    {
        var dynamicHeader = ShapeDefinition.Create(
            new ShapeStreamOptions { Table = "runners", Headers = new Dictionary<string, RequestValue> { ["Authorization"] = RequestValue.From(() => "x") } },
            TestElectricJsonContext.Default.FakeRunnerRow);
        var dynamicParam = ShapeDefinition.Create(
            new ShapeStreamOptions { Table = "runners", Params = new Dictionary<string, RequestValue> { ["token"] = RequestValue.From(() => "x") } },
            TestElectricJsonContext.Default.FakeRunnerRow);
        using var http = new HttpClient();
        var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("http://localhost") });

        var perUser = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, _ => dynamicHeader);
        Assert.Throws<ArgumentException>(() => perUser.Resolve(Request("u1")));
        Assert.Throws<ArgumentException>(() => ElectricSourceKey.For<FakeRunnerRow, Guid>(dynamicParam));

        // A fixed shape is created once, so its delegate is a single instance; it is accepted (by name only).
        var fixedFactory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, dynamicParam);
        Assert.Contains("token:*", fixedFactory.Resolve(Request(null)).Key, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_IsEqualForEqualShapes_AndDistinctPerUser()
    {
        using var http = new HttpClient();
        var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("http://localhost") });
        var perUser = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, context => OwnedBy(context.User.FindFirstValue("sub") ?? "anonymous"));

        Assert.True(perUser.IsRequestDependent);
        var u1 = perUser.Resolve(Request("u1"));
        var u1Again = perUser.Resolve(Request("u1")); // a token refresh: a new principal with the same claims
        var u2 = perUser.Resolve(Request("u2"));
        Assert.Equal(u1, u1Again);
        Assert.Equal(u1.GetHashCode(), u1Again.GetHashCode());
        Assert.NotEqual(u1, u2);
        Assert.Equal(OwnedBy("u1"), Assert.IsType<ShapeDefinition<FakeRunnerRow>>(u1.State));

        var fixedFactory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, OwnedBy("shared"));
        Assert.False(fixedFactory.IsRequestDependent);
        Assert.Same(fixedFactory.Resolve(Request("u1")), fixedFactory.Resolve(Request(null)));
        Assert.Equal(ElectricSourceKey.For<FakeRunnerRow, Guid>(OwnedBy("shared")), fixedFactory.Resolve(Request("u1")));
    }

    [Fact]
    public void Create_RejectsRefsWithoutAShapeDefinition()
    {
        using var http = new HttpClient();
        var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri("http://localhost") });
        var factory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, OwnedBy("u1"));
        Assert.Throws<ArgumentException>(() => factory.Create(new LiveSourceRef("electric:v1:whatever"), null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("in-memory")]
    [InlineData("electric1:")]
    [InlineData("electric1:h7")]
    [InlineData("electric1:@5_0")]
    [InlineData("electric1:h7@")]
    [InlineData("electric1:h7@5_0@x")]
    [InlineData("electric1:h7@now")]
    public void ResumeToken_RejectsMalformedTokens(string? token) =>
        Assert.False(ElectricResumeToken.TryParse(token, out _, out _));

    [Fact]
    public void ResumeToken_RoundTripsHandlesAndOffsetsWithReservedCharacters()
    {
        var token = ElectricResumeToken.Encode("12345-1700000000@x:y", new Offset("26800584_4"));
        Assert.True(ElectricResumeToken.TryParse(token, out var handle, out var offset));
        Assert.Equal("12345-1700000000@x:y", handle);
        Assert.Equal(new Offset("26800584_4"), offset);
    }

    [Fact]
    public async Task Seed_RoundTrip_ResumesTheShapeFromTheCapturedHandleAndOffset()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var shape = OwnedBy("u1");

        // "Prerender": sync, then capture a seed.
        LiveSeed<FakeRunnerRow> seed;
        string key;
        await using (var prerender = await ScriptedElectric.StartAsync())
        {
            await using var client = prerender.CreateClient();
            var factory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, context => OwnedBy(context.User.FindFirstValue("sub")!));
            var source = factory.Resolve(Request("u1"));
            key = source.Key;
            await using var live = factory.Create(source, null);
            Assert.Null(live.CreateSeed()); // not observed yet

            var rec = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
            var first = rec.NextAsync();
            using var sub = live.Sync.Batches.Subscribe(rec);
            prerender.Respond("h7", upToDate: true, Msg.Insert("r1", a, "alpha"));
            await first;

            seed = live.CreateSeed()! with { SourceKey = key };
            Assert.Equal(string.Empty, live.CreateSeed()!.SourceKey);
        }

        Assert.NotNull(seed.ResumeToken);
        var seeded = Assert.Single(seed.Rows);
        Assert.Equal(("r1", a), (seeded.SourceRowKey, seeded.Row.Id));

        // "Interactive side": a fresh client resumes from the token, keeping the seeded row and catching up.
        await using var electric = await ScriptedElectric.StartAsync();
        await using var interactive = electric.CreateClient();
        var interactiveFactory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(interactive, r => r.Id, context => OwnedBy(context.User.FindFirstValue("sub")!));
        var resolved = interactiveFactory.Resolve(Request("u1"));
        Assert.Equal(key, resolved.Key);
        await using var resumed = interactiveFactory.Create(resolved, seed);
        var rec2 = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
        var reset = rec2.NextAsync();
        using var sub2 = resumed.Sync.Batches.Subscribe(rec2);
        electric.Respond("h7", upToDate: true, Msg.Insert("r2", b, "beta"));
        var batch = await reset;

        Assert.True(batch.IsReset);
        Assert.Equal(new[] { a, b }.Order(), batch.Upserts.Select(r => r.Id).Order());
        var request = electric.Server.Requests.First();
        Assert.Equal("h7", request["handle"]);
        Assert.Equal("0_1", request["offset"]);
        Assert.Equal("u1", request["params[1]"]);
    }

    // Cursor (PR #393, ElectricLiveSync.cs:126): the resume token dropped the snapshot evidence, so a txid visible only
    // through the prerender snapshot never resolved after resuming.
    [Fact]
    public async Task Seed_CarriesTheSnapshotEvidence_SoAResumedSourceResolvesTxIdsItCovers()
    {
        LiveSeed<FakeRunnerRow> seed;
        var factoryFor = (ElectricClient c) => new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(c, r => r.Id, OwnedBy("u1"));
        await using (var prerender = await ScriptedElectric.StartAsync())
        {
            await using var client = prerender.CreateClient();
            var factory = factoryFor(client);
            await using var live = factory.Create(factory.Resolve(Request(null)), null);
            var rec = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
            var first = rec.NextAsync();
            using var sub = live.Sync.Batches.Subscribe(rec);
            prerender.Respond("h1", upToDate: true, Msg.Insert("r1", Guid.NewGuid(), "alpha"), Msg.SnapshotEnd(747, 750));
            await first;
            seed = live.CreateSeed()!;
        }

        await using var electric = await ScriptedElectric.StartAsync();
        await using var interactive = electric.CreateClient();
        var resumedFactory = factoryFor(interactive);
        await using var resumed = resumedFactory.Create(resumedFactory.Resolve(Request(null)), seed);
        var rec2 = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
        var reset = rec2.NextAsync();
        using var sub2 = resumed.Sync.Batches.Subscribe(rec2);
        electric.Respond("h1", upToDate: true);
        await reset;

        await ((ElectricLiveSync<FakeRunnerRow, Guid>)resumed.Sync).WaitForTxAsync(749, TimeSpan.FromSeconds(5));
        Assert.Equal("0_1", electric.Server.Requests.First()["offset"]);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData(null)]
    public async Task Seed_WithABadOrMissingToken_SyncsFromScratch(string? token)
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var factory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, OwnedBy("u1"));
        var source = factory.Resolve(Request(null));
        var stale = new LiveSeed<FakeRunnerRow>(source.Key, token, [new LiveSeedRow<FakeRunnerRow>("r9", new FakeRunnerRow(Guid.NewGuid(), "stale", "idle", 0))]);
        await using var live = factory.Create(source, stale);
        var rec = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
        var first = rec.NextAsync();
        using var sub = live.Sync.Batches.Subscribe(rec);
        electric.Respond(Msg.Insert("r1", Guid.NewGuid(), "fresh"));
        var batch = await first;

        Assert.Equal(["fresh"], batch.Upserts.Select(r => r.Label));
        Assert.Equal("-1", electric.Server.Requests.First()["offset"]);
    }

    [Fact]
    public async Task Seed_WithAnExpiredHandle_GetsA409_AndResyncs()
    {
        await using var electric = await ScriptedElectric.StartAsync();
        await using var client = electric.CreateClient();
        var factory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(client, r => r.Id, OwnedBy("u1"));
        var source = factory.Resolve(Request(null));
        var token = ElectricResumeToken.Encode("gone", new Offset("5_0"));
        var stale = new LiveSeed<FakeRunnerRow>(source.Key, token, [new LiveSeedRow<FakeRunnerRow>("r9", new FakeRunnerRow(Guid.NewGuid(), "stale", "idle", 0))]);
        await using var live = factory.Create(source, stale);
        var rec = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
        var first = rec.NextAsync();
        using var sub = live.Sync.Batches.Subscribe(rec);
        electric.Respond409("h2");
        electric.Respond("h2", upToDate: true, Msg.Insert("r1", Guid.NewGuid(), "fresh"));
        var batch = await first;

        Assert.True(batch.IsReset);
        Assert.Equal(["fresh"], batch.Upserts.Select(r => r.Label));
        Assert.Equal("gone", electric.Server.Requests.First()["handle"]);
    }

    [Fact]
    public void Seed_ForADifferentSourceKey_IsIgnored()
    {
        var shape = OwnedBy("u1");
        var source = ElectricSourceKey.For<FakeRunnerRow, Guid>(shape);
        var token = ElectricResumeToken.Encode("h7", new Offset("5_0"));
        var other = new LiveSeed<FakeRunnerRow>(ElectricSourceKey.For<FakeRunnerRow, Guid>(OwnedBy("u2")).Key, token, []);
        Assert.Null(ElectricLiveSourceFactory<FakeRunnerRow, Guid>.ToShapeSeed(source, shape, other));
        Assert.NotNull(ElectricLiveSourceFactory<FakeRunnerRow, Guid>.ToShapeSeed(source, shape, other with { SourceKey = source.Key }));
    }

    private static string Key(ShapeStreamOptions options) =>
        ElectricSourceKey.For<FakeRunnerRow, Guid>(ShapeDefinition.Create(options, TestElectricJsonContext.Default.FakeRunnerRow)).Key;
}
