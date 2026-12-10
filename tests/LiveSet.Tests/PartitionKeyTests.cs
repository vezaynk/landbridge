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
        Assert.Equal("user:id%3Aada", new LiveContext(Authenticated(new Claim(ClaimTypes.NameIdentifier, "ada"))).PartitionKey);
        Assert.Equal("user:name%3Aanonymous", new LiveContext(Authenticated(new Claim(ClaimTypes.Name, "anonymous"))).PartitionKey);
    }

    [Fact]
    public void ANameOnlyUser_NeverSharesWithAnotherUsersStableId()
    {
        // A display name is not an id: "ada" by name must not share a pull with the user whose id is "ada".
        var byName = new LiveContext(Authenticated(new Claim(ClaimTypes.Name, "ada"))).PartitionKey;
        Assert.Equal("user:name%3Aada", byName);
        Assert.NotEqual(new LiveContext(Authenticated(new Claim(ClaimTypes.NameIdentifier, "ada"))).PartitionKey, byName);
        Assert.NotEqual(new LiveContext(Authenticated(new Claim("sub", "ada"))).PartitionKey, byName);
    }

    [Fact]
    public void AnOidcSubject_IsTheStableId()
    {
        Assert.Equal("user:id%3Aada", new LiveContext(Authenticated(new Claim("sub", "ada"))).PartitionKey);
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
        Assert.Equal("user:id%3Aa%7Cb|beta=true|tenant=42|workspace=x%3Dy", context.PartitionKey);
    }

    [Fact]
    public void AValueWithNoStableText_HasNoPartition()
    {
        var context = new LiveContext(Anonymous, new Dictionary<string, object> { ["filter"] = new object() });
        Assert.Null(context.PartitionKey);
    }
}
