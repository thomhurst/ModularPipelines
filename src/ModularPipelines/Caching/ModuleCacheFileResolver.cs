using System.Collections.Concurrent;

namespace ModularPipelines.Caching;

internal static class ModuleCacheFileResolver
{
    private static readonly ConcurrentDictionary<string, StringComparer> PathComparers =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Resolves cache input files. Patterns prefixed with <c>!</c> exclude paths, whatever their position,
    /// and excluded directories are never opened.
    /// </summary>
    public static IReadOnlyList<string> ResolveInputFiles(
        string workingDirectory,
        IEnumerable<string> patterns,
        int maximumFiles,
        string? excludedDirectory = null)
    {
        var inclusions = new List<string>();
        var exclusions = new List<string>();
        foreach (var pattern in patterns)
        {
            CacheInputPattern.ThrowIfInvalid(pattern);
            if (CacheInputPattern.TryGetExclusion(pattern, out var exclusion))
            {
                exclusions.Add(exclusion);
            }
            else
            {
                inclusions.Add(pattern);
            }
        }

        if (exclusions.Count == 0)
        {
            return ResolveFiles(workingDirectory, inclusions, maximumFiles, excludedDirectory, rejectLinkedPaths: true);
        }

        if (inclusions.Count == 0)
        {
            throw new InvalidOperationException(
                "Cache inputs declare only exclusion patterns. Declare at least one pattern without a '!' prefix.");
        }

        return ResolveFiles(
            workingDirectory,
            inclusions,
            maximumFiles,
            excludedDirectory,
            rejectLinkedPaths: true,
            CreateExclusions(workingDirectory, exclusions));
    }

    public static IReadOnlyList<string> ResolveFiles(
        string workingDirectory,
        IEnumerable<string> patterns,
        int maximumFiles,
        string? excludedDirectory = null,
        bool rejectLinkedPaths = false,
        ModuleCacheExclusions? exclusions = null)
    {
        var patternArray = patterns.ToArray();
        if (rejectLinkedPaths)
        {
            RejectLinkedPaths(workingDirectory, patternArray, exclusions);
        }

        return ResolvePaths(
            workingDirectory,
            patternArray,
            maximumFiles,
            nameof(maximumFiles),
            "The maximum input file count must be positive.",
            excludedDirectory,
            path => ResolveExactFilePattern(path, exclusions),
            (root, shouldVisit) => EnumerateWithoutFollowingDirectoryLinks(root, includeDirectories: false, exclusions, shouldVisit),
            maximum => $"Cache input expansion exceeded the configured limit of {maximum:N0} files. "
                       + "Narrow the input globs or increase ModuleCacheOptions.MaxInputFiles.",
            exclusions: exclusions);
    }

    public static IReadOnlyList<string> ResolveDirectories(
        string workingDirectory,
        IEnumerable<string> patterns,
        int maximumDirectories,
        string? excludedDirectory = null)
    {
        return ResolvePaths(
            workingDirectory,
            patterns,
            maximumDirectories,
            nameof(maximumDirectories),
            "The maximum directory count must be positive.",
            excludedDirectory,
            ResolveExactDirectoryPattern,
            static (root, shouldVisit) => EnumerateWithoutFollowingDirectoryLinks(root, includeDirectories: true, shouldVisit: shouldVisit),
            maximum => $"Cache artifact expansion exceeded the configured limit of {maximum:N0} directories.");
    }

    public static IReadOnlyList<string> ResolveDirectoryLinks(
        string workingDirectory,
        IEnumerable<string> patterns,
        int maximumLinks,
        string? excludedDirectory = null)
    {
        return ResolvePaths(
            workingDirectory,
            patterns,
            maximumLinks,
            nameof(maximumLinks),
            "The maximum directory link count must be positive.",
            excludedDirectory,
            ResolveExactDirectoryLinkPattern,
            EnumerateDirectoryLinksWithoutFollowing,
            maximum => $"Cache artifact expansion exceeded the configured limit of {maximum:N0} directory links.",
            allowFinalLinkedComponent: true);
    }

    public static string GetRelativePath(string workingDirectory, string path)
    {
        var root = Path.GetFullPath(workingDirectory);
        var fullPath = Path.GetFullPath(path);
        EnsureContained(root, fullPath);
        return NormalizeSeparators(Path.GetRelativePath(root, fullPath));
    }

    public static bool IsWithinDeclaredArtifactScope(
        string workingDirectory,
        string path,
        IEnumerable<string> patterns)
    {
        var root = Path.GetFullPath(workingDirectory);
        var fullPath = Path.GetFullPath(path);
        EnsureContained(root, fullPath);
        var relativePath = NormalizeSeparators(Path.GetRelativePath(root, fullPath));
        var ignoreCase = GetPathComparer(root) == StringComparer.OrdinalIgnoreCase;

        foreach (var rawPattern in patterns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rawPattern);
            var pattern = NormalizePattern(root, rawPattern);
            if (pattern.IndexOfAny(['*', '?']) >= 0)
            {
                if (relativePath != "."
                    && new ModuleCacheGlob(pattern, ignoreCase).IsMatch(relativePath))
                {
                    return true;
                }

                continue;
            }

            var declaredRoot = GetContainedPath(root, pattern);
            if (IsWithin(declaredRoot, fullPath, GetPathComparer(root)))
            {
                return true;
            }
        }

        return false;
    }

    internal static StringComparer GetPathComparer(string root) =>
        PathComparers.GetOrAdd(
            Path.GetFullPath(root),
            static path => IsCaseSensitiveFileSystem(path)
                ? StringComparer.Ordinal
                : StringComparer.OrdinalIgnoreCase);

    internal static bool IsWithin(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        return IsWithin(fullRoot, Path.GetFullPath(path), GetPathComparer(fullRoot));
    }

    private static string[] ResolvePaths(
        string workingDirectory,
        IEnumerable<string> patterns,
        int maximumPaths,
        string maximumPathsParameterName,
        string invalidMaximumMessage,
        string? excludedDirectory,
        Func<string, IEnumerable<string>> resolveExactPattern,
        Func<string, Func<string, bool>, IEnumerable<string>> enumeratePaths,
        Func<int, string> expansionLimitMessage,
        bool allowFinalLinkedComponent = false,
        ModuleCacheExclusions? exclusions = null)
    {
        if (maximumPaths <= 0)
        {
            throw new ArgumentOutOfRangeException(maximumPathsParameterName, invalidMaximumMessage);
        }

        var root = Path.GetFullPath(workingDirectory);
        var excludedRoot = excludedDirectory is null
            ? null
            : Path.GetFullPath(excludedDirectory);
        if (excludedRoot is not null && !IsWithin(root, excludedRoot))
        {
            excludedRoot = null;
        }

        var pathComparer = GetPathComparer(root);
        var paths = new HashSet<string>(pathComparer);
        var globs = new List<ModuleCacheGlob>();
        var searchRoots = new List<string>();

        foreach (var rawPattern in patterns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rawPattern);
            var pattern = NormalizePattern(root, rawPattern);

            var wildcardIndex = pattern.IndexOfAny(['*', '?']);
            if (wildcardIndex >= 0)
            {
                globs.Add(new ModuleCacheGlob(
                    pattern,
                    pathComparer == StringComparer.OrdinalIgnoreCase));
                searchRoots.Add(GetGlobSearchRoot(root, pattern, wildcardIndex));
                continue;
            }

            var path = GetContainedPath(root, pattern);

            // Check before walking the path: another module may be deleting an excluded directory.
            if (exclusions?.IsExcluded(path) == true)
            {
                continue;
            }

            if (HasLinkedDirectoryComponent(root, path, allowFinalLinkedComponent))
            {
                continue;
            }

            AddPaths(
                paths,
                resolveExactPattern(path),
                maximumPaths,
                excludedRoot,
                expansionLimitMessage);
        }

        if (globs.Count > 0)
        {
            // Walk down from the root, rather than starting at each search root, so that paths keep
            // their on-disk casing, links are not followed and overlapping globs share one scan.
            foreach (var path in enumeratePaths(root, CanContainMatches))
            {
                var relativePath = NormalizeSeparators(Path.GetRelativePath(root, path));
                if (globs.Any(glob => glob.IsMatch(relativePath)))
                {
                    AddPath(paths, path, maximumPaths, excludedRoot, expansionLimitMessage);
                }
            }
        }

        return [.. paths.Order(pathComparer)];

        // True beneath a search root, and for the directories that lead to one.
        bool CanContainMatches(string path) => searchRoots.Any(searchRoot =>
            IsWithin(searchRoot, path, pathComparer) || IsWithin(path, searchRoot, pathComparer));
    }

    private static ModuleCacheExclusions CreateExclusions(string workingDirectory, IEnumerable<string> patterns)
    {
        var root = Path.GetFullPath(workingDirectory);
        var paths = new List<string>();
        var globs = new List<string>();
        foreach (var rawPattern in patterns)
        {
            var pattern = NormalizePattern(root, rawPattern);
            if (pattern.IndexOfAny(['*', '?']) >= 0)
            {
                globs.Add(pattern);
            }
            else
            {
                paths.Add(Path.TrimEndingDirectorySeparator(GetContainedPath(root, pattern)));
            }
        }

        return new ModuleCacheExclusions(root, paths, globs, GetPathComparer(root));
    }

    private static IEnumerable<string> ResolveExactFilePattern(string path, ModuleCacheExclusions? exclusions)
    {
        if (new DirectoryInfo(path).LinkTarget is not null)
        {
            return [];
        }

        if (File.Exists(path) || new FileInfo(path).LinkTarget is not null)
        {
            return [path];
        }

        return Directory.Exists(path)
            ? EnumerateWithoutFollowingDirectoryLinks(path, includeDirectories: false, exclusions)
            : [];
    }

    private static IEnumerable<string> ResolveExactDirectoryPattern(string path)
    {
        return Directory.Exists(path)
            ? EnumerateDirectoryAndDescendants(path)
            : [];
    }

    private static IEnumerable<string> ResolveExactDirectoryLinkPattern(string path)
    {
        if (new DirectoryInfo(path).LinkTarget is not null)
        {
            return [path];
        }

        if (!Directory.Exists(path))
        {
            return [];
        }

        return IsDirectoryLink(path)
            ? [path]
            : EnumerateDirectoryLinksWithoutFollowing(path);
    }

    private static IEnumerable<string> EnumerateDirectoryAndDescendants(string root)
    {
        yield return root;

        foreach (var directory in EnumerateWithoutFollowingDirectoryLinks(root, includeDirectories: true))
        {
            yield return directory;
        }
    }

    private static IEnumerable<string> EnumerateWithoutFollowingDirectoryLinks(
        string root,
        bool includeDirectories,
        ModuleCacheExclusions? exclusions = null,
        Func<string, bool>? shouldVisit = null)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(root);

        while (pendingDirectories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                // Check before reading attributes: another module may be deleting a skipped entry.
                if (shouldVisit?.Invoke(entry) == false || exclusions?.IsExcluded(entry) == true)
                {
                    continue;
                }

                var attributes = File.GetAttributes(entry);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (!isDirectory)
                {
                    if (!includeDirectories)
                    {
                        yield return entry;
                    }

                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (includeDirectories)
                {
                    yield return entry;
                }

                pendingDirectories.Push(entry);
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectoryLinksWithoutFollowing(
        string root,
        Func<string, bool>? shouldVisit = null)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(root);

        while (pendingDirectories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (shouldVisit?.Invoke(entry) == false)
                {
                    continue;
                }

                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    yield return entry;
                    continue;
                }

                pendingDirectories.Push(entry);
            }
        }
    }

    private static void RejectLinkedPaths(
        string workingDirectory,
        IEnumerable<string> patterns,
        ModuleCacheExclusions? exclusions)
    {
        var root = Path.GetFullPath(workingDirectory);
        foreach (var rawPattern in patterns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rawPattern);
            var pattern = NormalizePattern(root, rawPattern);
            var wildcardIndex = pattern.IndexOfAny(['*', '?']);
            var searchRoot = wildcardIndex < 0
                ? GetContainedPath(root, pattern)
                : GetGlobSearchRoot(root, pattern, wildcardIndex);
            if (exclusions?.IsExcluded(searchRoot) == true)
            {
                continue;
            }

            var linkedPath = wildcardIndex < 0
                ? GetLinkedComponent(root, searchRoot)
                  ?? (Directory.Exists(searchRoot)
                      ? EnumerateLinksWithoutFollowing(searchRoot, exclusions).FirstOrDefault()
                      : null)
                : GetLinkedPathMatchingGlob(root, searchRoot, pattern, exclusions);
            if (linkedPath is not null)
            {
                throw new InvalidOperationException(
                    $"Cache input pattern '{rawPattern}' traverses symbolic link "
                    + $"'{GetRelativePath(root, linkedPath)}'. Symbolic-linked cache inputs "
                    + "cannot be fingerprinted safely.");
            }
        }
    }

    private static string? GetLinkedPathMatchingGlob(
        string root,
        string searchRoot,
        string pattern,
        ModuleCacheExclusions? exclusions)
    {
        var glob = new ModuleCacheGlob(
            pattern,
            GetPathComparer(root) == StringComparer.OrdinalIgnoreCase);
        var linkedComponent = GetLinkedComponent(root, searchRoot);
        if (linkedComponent is not null)
        {
            return LinkedPathMatchesGlob(root, linkedComponent, glob, exclusions)
                ? linkedComponent
                : null;
        }

        if (!Directory.Exists(searchRoot))
        {
            return null;
        }

        return EnumerateLinksWithoutFollowing(searchRoot, exclusions)
            .FirstOrDefault(linkedPath => LinkedPathMatchesGlob(root, linkedPath, glob, exclusions));
    }

    private static bool LinkedPathMatchesGlob(
        string root,
        string linkedPath,
        ModuleCacheGlob glob,
        ModuleCacheExclusions? exclusions)
    {
        var relativePath = NormalizeSeparators(Path.GetRelativePath(root, linkedPath));
        if (!IsDirectoryLink(linkedPath))
        {
            return glob.IsMatch(relativePath);
        }

        return Directory.Exists(linkedPath)
               && EnumerateWithoutFollowingDirectoryLinks(
                       linkedPath,
                       includeDirectories: false,
                       exclusions)
                   .Select(path => NormalizeSeparators(Path.GetRelativePath(root, path)))
                   .Any(glob.IsMatch);
    }

    private static string GetGlobSearchRoot(string root, string pattern, int wildcardIndex)
    {
        var separatorIndex = pattern.LastIndexOf('/', wildcardIndex);
        return GetContainedPath(root, separatorIndex < 0 ? "." : pattern[..separatorIndex]);
    }

    private static string? GetLinkedComponent(string root, string path)
    {
        var relativePath = Path.GetRelativePath(root, path);
        if (relativePath == ".")
        {
            return null;
        }

        var currentPath = root;
        foreach (var component in relativePath.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);
            if (IsLink(currentPath))
            {
                return currentPath;
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateLinksWithoutFollowing(
        string root,
        ModuleCacheExclusions? exclusions)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(root);

        while (pendingDirectories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (exclusions?.IsExcluded(entry) == true)
                {
                    continue;
                }

                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    yield return entry;
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pendingDirectories.Push(entry);
                }
            }
        }
    }

    private static bool IsLink(string path) =>
        new FileInfo(path).LinkTarget is not null
        || new DirectoryInfo(path).LinkTarget is not null;

    private static bool IsDirectoryLink(string path)
    {
        var attributes = File.GetAttributes(path);
        return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint))
               == (FileAttributes.Directory | FileAttributes.ReparsePoint);
    }

    private static bool HasLinkedDirectoryComponent(
        string root,
        string path,
        bool allowFinalLinkedComponent)
    {
        var relativePath = Path.GetRelativePath(root, path);
        var currentPath = root;
        var components = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        for (var index = 0; index < components.Length; index++)
        {
            currentPath = Path.Combine(currentPath, components[index]);
            if (Directory.Exists(currentPath)
                && IsDirectoryLink(currentPath)
                && (!allowFinalLinkedComponent || index < components.Length - 1))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePattern(string root, string pattern)
    {
        var normalized = NormalizeSeparators(pattern.Trim());
        if (Path.IsPathRooted(pattern))
        {
            var wildcardIndex = normalized.IndexOfAny(['*', '?']);
            var nonWildcardPrefix = wildcardIndex < 0 ? normalized : normalized[..wildcardIndex];
            EnsureContained(root, Path.GetFullPath(nonWildcardPrefix));
            normalized = NormalizeSeparators(Path.GetRelativePath(root, pattern));
        }

        // Globs match relative paths, which never start with "./".
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..].TrimStart('/');
        }

        if (normalized == ".." || normalized.StartsWith("../", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cache path pattern '{pattern}' escapes working directory '{root}'.");
        }

        return normalized.TrimStart('/');
    }

    private static string GetContainedPath(string root, string relativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        EnsureContained(root, fullPath);
        return fullPath;
    }

    private static void EnsureContained(string root, string path)
    {
        if (!IsWithin(root, path))
        {
            throw new InvalidOperationException($"Path '{path}' escapes working directory '{root}'.");
        }
    }

    private static void AddPaths(
        HashSet<string> paths,
        IEnumerable<string> candidates,
        int maximumPaths,
        string? excludedRoot,
        Func<int, string> expansionLimitMessage)
    {
        foreach (var candidate in candidates)
        {
            AddPath(paths, candidate, maximumPaths, excludedRoot, expansionLimitMessage);
        }
    }

    private static void AddPath(
        HashSet<string> paths,
        string path,
        int maximumPaths,
        string? excludedRoot,
        Func<int, string> expansionLimitMessage)
    {
        var fullPath = Path.GetFullPath(path);
        if (excludedRoot is not null && IsWithin(excludedRoot, fullPath))
        {
            return;
        }

        paths.Add(fullPath);
        if (paths.Count > maximumPaths)
        {
            throw new InvalidOperationException(expansionLimitMessage(maximumPaths));
        }
    }

    internal static bool IsWithin(string root, string path, StringComparer pathComparer)
    {
        if (pathComparer.Equals(root, path))
        {
            return true;
        }

        var prefixLength = root.Length;
        if (!Path.EndsInDirectorySeparator(root)
            && (path.Length <= prefixLength
                || (path[prefixLength] != Path.DirectorySeparatorChar
                    && path[prefixLength] != Path.AltDirectorySeparatorChar)))
        {
            return false;
        }

        return path.Length > prefixLength
               && pathComparer.Equals(root, path[..prefixLength]);
    }

    private static string NormalizeSeparators(string path) => path.Replace('\\', '/');

    private static bool IsCaseSensitiveFileSystem(string root)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(root));
             current.Parent is not null;
             current = current.Parent)
        {
            var actualName = Directory
                .EnumerateFileSystemEntries(current.Parent.FullName)
                .Select(Path.GetFileName)
                .FirstOrDefault(name =>
                    string.Equals(name, current.Name, StringComparison.OrdinalIgnoreCase));
            if (actualName is null || !TryToggleAsciiLetter(actualName, out var alternateName))
            {
                continue;
            }

            var alternatePath = Path.Combine(current.Parent.FullName, alternateName);
            if (!Directory.Exists(alternatePath))
            {
                return true;
            }

            var siblingNames = Directory
                .EnumerateFileSystemEntries(current.Parent.FullName)
                .Select(Path.GetFileName)
                .ToHashSet(StringComparer.Ordinal);
            return siblingNames.Contains(actualName) && siblingNames.Contains(alternateName);
        }

        return true;
    }

    private static bool TryToggleAsciiLetter(string value, out string toggled)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is >= 'a' and <= 'z')
            {
                toggled = value[..index]
                          + char.ToUpperInvariant(character)
                          + value[(index + 1)..];
                return true;
            }

            if (character is >= 'A' and <= 'Z')
            {
                toggled = value[..index]
                          + char.ToLowerInvariant(character)
                          + value[(index + 1)..];
                return true;
            }
        }

        toggled = value;
        return false;
    }
}
