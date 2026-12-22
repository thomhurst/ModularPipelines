using ModularPipelines.Caching;

namespace ModularPipelines;

/// <summary>
/// Declares files whose contents determine whether a module's cached result is reusable.
/// </summary>
/// <remarks>
/// Patterns are evaluated relative to <see cref="Caching.ModuleCacheOptions.WorkingDirectory"/>.
/// Standard <c>*</c>, <c>?</c>, and recursive <c>**</c> glob wildcards are supported.
/// A <c>!</c> prefix excludes paths, for example <c>!**/node_modules/**</c>. Exclusions apply to all of the
/// module's inputs regardless of declaration order, and excluded directories are not scanned.
/// Cache fingerprints also include direct dependency results. A dependency's result must change
/// whenever upstream state relevant to a cached dependent changes.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class CacheInputsAttribute : Attribute
{
    /// <summary>
    /// Gets the input glob patterns.
    /// </summary>
    public IReadOnlyList<string> Patterns { get; }

    /// <summary>
    /// Initialises a new instance of the <see cref="CacheInputsAttribute"/> class.
    /// </summary>
    /// <param name="patterns">One or more input file paths or glob patterns. Prefix a pattern with <c>!</c> to exclude it.</param>
    public CacheInputsAttribute(params string[] patterns)
    {
        CacheInputPattern.ThrowIfInvalid(patterns);
        Patterns = [.. patterns];
    }
}
