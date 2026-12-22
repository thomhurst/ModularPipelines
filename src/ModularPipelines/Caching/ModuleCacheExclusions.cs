namespace ModularPipelines.Caching;

/// <summary>
/// Decides which entries a cache input scan skips.
/// </summary>
/// <param name="root">The full path that glob patterns are relative to.</param>
/// <param name="paths">Full paths excluded together with everything beneath them.</param>
/// <param name="globs">Normalized glob patterns that exclude matching files.</param>
/// <param name="pathComparer">The path comparer of the file system that contains the root.</param>
internal sealed class ModuleCacheExclusions(
    string root,
    IReadOnlyList<string> paths,
    IEnumerable<string> globs,
    StringComparer pathComparer)
{
    private const string TreeSuffix = "/**";

    private readonly ExcludedGlob[] _globs = [.. globs.Select(pattern => ExcludedGlob.Create(pattern, pathComparer == StringComparer.OrdinalIgnoreCase))];

    /// <summary>
    /// Returns whether a file is excluded, or a directory is excluded together with its whole tree.
    /// Never throws when the entry has been deleted concurrently.
    /// </summary>
    public bool IsExcluded(string path)
    {
        if (paths.Any(excluded => ModuleCacheFileResolver.IsWithin(excluded, path, pathComparer)))
        {
            return true;
        }

        // On Unix a backslash is part of a file name, so "bin\a.cs" is not inside "bin".
        var relativePath = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        if (relativePath == ".")
        {
            // Globs match entries beneath the root, never the root itself.
            return false;
        }

        var matchesFile = false;
        var matchesTree = false;
        foreach (var glob in _globs)
        {
            var matches = glob.Files.IsMatch(relativePath);
            matchesFile |= matches;
            matchesTree |= glob.Tree is not null && (matches || glob.Tree.IsMatch(relativePath));
        }

        // "bin/**" does not exclude a file named "bin", and "*.cs" does not exclude the
        // contents of a directory named "generated.cs".
        return (matchesFile && matchesTree)
               || (matchesTree && !File.Exists(path))
               || (matchesFile && !Directory.Exists(path));
    }

    /// <param name="Files">Matches excluded files.</param>
    /// <param name="Tree">Matches directories whose every descendant is excluded.</param>
    private sealed record ExcludedGlob(ModuleCacheGlob Files, ModuleCacheGlob? Tree)
    {
        public static ExcludedGlob Create(string pattern, bool ignoreCase)
        {
            if (pattern.EndsWith('/'))
            {
                pattern += "**";
            }

            return new ExcludedGlob(
                new ModuleCacheGlob(pattern, ignoreCase),
                pattern.EndsWith(TreeSuffix, StringComparison.Ordinal)
                    ? new ModuleCacheGlob(pattern[..^TreeSuffix.Length], ignoreCase)
                    : null);
        }
    }
}
