using LayoutSync.Services;

namespace LayoutSync.Tests;

/// <summary>The write-policy checker for tests that are not about the check.</summary>
internal static class WritePolicyChecks
{
    /// <summary>A checker with no API address: it sends nothing and reports every policy file as not checked.</summary>
    public static WritePolicyChecker WithoutApi() => new(new HttpClient(), new WritePolicyCheckTarget(null, null));
}
