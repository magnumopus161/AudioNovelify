using Xunit;

namespace AudioNovelify.Gateway.Tests;

// AppPaths.OverridableRoot is static mutable state that lets tests redirect the
// data directory away from the real %LocalAppData%. xUnit runs test collections
// in parallel within one assembly, so every class that touches it must share a
// collection or they clobber each other's root mid-test.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppPathsCollection
{
    public const string Name = "AppPaths";
}
