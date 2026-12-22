namespace AudioNovelify.UnoFlow.Tests.Probe;

/// <summary>
/// Guarded-skip probe. This repo pins xunit v2, which has NO built-in skip: every
/// test that would skip must PASS. Gated tests therefore check the precondition
/// and return early when their sibling dependency is missing; when it appears,
/// the same test runs for real with no edits needed.
/// </summary>
public static class GuardedTypeProbe
{
    /// <summary>Whether a fully-qualified type is present in this test assembly.</summary>
    public static bool HasType(string fullName)
    {
        try
        {
            return typeof(GuardedTypeProbe).Assembly.GetType(fullName, throwOnError: false) is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when the named sibling type exists; false means "skip me now, activate later".</summary>
    public static bool SiblingPresent(string fullName) => HasType(fullName);
}