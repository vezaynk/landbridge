using System.Security.Claims;
using LiveSet;

namespace LiveSet.Tests;

public sealed class PartitionKeyTests
{
    private static ClaimsPrincipal Anonymous => new(new ClaimsIdentity());

    private static ClaimsPrincipal Authenticated(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void Anonymous_IsOnePartition()
    {
        Assert.Equal("user:anonymous", new LiveContext(Anonymous).PartitionKey);
    }

    [Fact]
    public void AUser_IsTheirStableId_AndNeverCollidesWithAnonymous()
    {
        Assert.Equal("user:test::::id:ada", new LiveContext(Authenticated(new Claim(ClaimTypes.NameIdentifier, "ada"))).PartitionKey);
        Assert.Equal("user:test::::name:anonymous", new LiveContext(Authenticated(new Claim(ClaimTypes.Name, "anonymous"))).PartitionKey);
    }

    [Fact]
    public void ANameOnlyUser_NeverSharesWithAnotherUsersStableId()
    {
        // A display name is not an id: "ada" by name must not share a pull with the user whose id is "ada".
        var byName = new LiveContext(Authenticated(new Claim(ClaimTypes.Name, "ada"))).PartitionKey;
        Assert.Equal("user:test::::name:ada", byName);
        Assert.NotEqual(new LiveContext(Authenticated(new Claim(ClaimTypes.NameIdentifier, "ada"))).PartitionKey, byName);
        Assert.NotEqual(new LiveContext(Authenticated(new Claim("sub", "ada"))).PartitionKey, byName);
    }

    [Fact]
    public void AnOidcSubject_IsTheStableId()
    {
        Assert.Equal("user:test::::id:ada", new LiveContext(Authenticated(new Claim("sub", "ada"))).PartitionKey);
    }

    [Fact]
    public void AnAuthenticatedUserWithNoIdOrName_HasNoPartition()
    {
        Assert.Null(new LiveContext(Authenticated(new Claim("role", "admin"))).PartitionKey);
    }

    [Fact]
    public void Values_AreInTheKey_InNameOrder_AndEscaped()
    {
        var user = Authenticated(new Claim(ClaimTypes.NameIdentifier, "a|b"));
        var context = new LiveContext(user, new Dictionary<string, object>
        {
            ["workspace"] = "x=y",
            ["tenant"] = 42,
            ["beta"] = true,
        });
        Assert.Equal("user:test::::id:a%7Cb|beta=true|tenant=42|workspace=x%3Dy", context.PartitionKey);
    }

    [Fact]
    public void AValueWithNoStableText_HasNoPartition()
    {
        var context = new LiveContext(Anonymous, new Dictionary<string, object> { ["filter"] = new object() });
        Assert.Null(context.PartitionKey);
    }

    [Fact]
    public void MultiIdentity_WithUnauthenticatedPrimary_IsNotAnonymous_AndIgnoresUnauthenticatedClaims()
    {
        var unauthenticatedPrimary = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "spoofed")]);
        var authenticatedSecondary = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "ada")], "cookie");
        var principal = new ClaimsPrincipal([unauthenticatedPrimary, authenticatedSecondary]);

        var key = new LiveContext(principal).PartitionKey;
        Assert.NotEqual("user:anonymous", key);
        Assert.Equal("user:cookie::::id:ada", key);
    }

    [Fact]
    public void DifferentProvidersIssuersAndTenants_ProduceDistinctPartitions()
    {
        var github = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1042")], "GitHub"));
        var google = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1042")], "Google"));
        var issuerA = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1042", ClaimValueTypes.String, "https://idp-a")], "Bearer"));
        var issuerB = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1042", ClaimValueTypes.String, "https://idp-b")], "Bearer"));
        var tenantA = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "1042"), new Claim("iss", "https://login.example"), new Claim("tid", "t1")], "Bearer"));
        var tenantB = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "1042"), new Claim("iss", "https://login.example"), new Claim("tid", "t2")], "Bearer"));

        string?[] keys =
        [
            new LiveContext(github).PartitionKey,
            new LiveContext(google).PartitionKey,
            new LiveContext(issuerA).PartitionKey,
            new LiveContext(issuerB).PartitionKey,
            new LiveContext(tenantA).PartitionKey,
            new LiveContext(tenantB).PartitionKey,
        ];
        Assert.All(keys, k => Assert.NotNull(k));
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void MultiIdentity_WithUnidentifiableSecondaryAuthenticatedIdentity_FailsClosed()
    {
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "ada")], "cookie"),
            new ClaimsIdentity([new Claim("role", "admin")], "bearer"),
        ]);
        Assert.Null(new LiveContext(principal).PartitionKey);
    }
}
