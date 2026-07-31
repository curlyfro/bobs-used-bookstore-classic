using Bookstore.Data;
using Microsoft.EntityFrameworkCore;

namespace Bookstore.Tests;

/// <summary>
/// Placeholder coverage so <c>dotnet test</c> reports a result rather than finding
/// zero tests. Real coverage arrives with the configuration, seed, middleware, and
/// repository suites.
/// </summary>
public class SmokeTests
{
    [Fact]
    public void ApplicationDbContext_IsResolvableFromReferencedAssembly()
    {
        var contextType = typeof(ApplicationDbContext);

        Assert.True(contextType.IsSubclassOf(typeof(DbContext)));
    }
}
