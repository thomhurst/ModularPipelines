using System.Text;
using ModularPipelines.FileSystem;

namespace ModularPipelines.Testing.UnitTests;

public class InMemoryFileSystemProviderLookupTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task MissingReadsDistinguishParentFromLeaf(bool missingParent) =>
        WithBothProviders(async (provider, root) =>
        {
            var parent = missingParent ? Path.Combine(root, "absent") : root;
            var path = Path.Combine(parent, "file");
            if (missingParent)
            {
                await AssertReadFailure<DirectoryNotFoundException>(provider, path);
            }
            else
            {
                await AssertReadFailure<FileNotFoundException>(provider, path);
            }

            await Assert.That(provider.DirectoryExists(parent)).IsEqualTo(!missingParent);
            await Assert.That(provider.FileExists(path)).IsFalse();
            provider.CreateDirectory(parent);
            using var retry = provider.Open(path, FileMode.CreateNew, FileAccess.ReadWrite);
            await Assert.That(retry.Length).IsEqualTo(0L);
        });

    [Test]
    public Task DirectoryReadsFailWithoutReservingThePath() =>
        WithBothProviders(async (provider, root) =>
        {
            var path = Path.Combine(root, "child");
            provider.CreateDirectory(path);
            await AssertReadFailure<UnauthorizedAccessException>(provider, path);

            await Assert.That(provider.DirectoryExists(path)).IsTrue();
            await Assert.That(provider.FileExists(path)).IsFalse();
            provider.DeleteDirectory(path, recursive: false);
            using var retry = provider.Open(path, FileMode.CreateNew, FileAccess.ReadWrite);
            await Assert.That(retry.Length).IsEqualTo(0L);
        });

    private static async Task AssertReadFailure<TException>(IFileSystemProvider provider, string path)
        where TException : Exception
    {
        await Assert.That(() => provider.OpenRead(path)).Throws<TException>();
        await Assert.That(() => provider.Open(path, FileMode.Open, FileAccess.Read)).Throws<TException>();
        await Assert.That(() => provider.ReadAllTextAsync(path)).Throws<TException>();
        await Assert.That(() => provider.ReadAllBytesAsync(path)).Throws<TException>();
    }

    [Test]
    public Task LengthRemainsAvailableDuringExclusiveRead() =>
        WithBothProviders(async (provider, root) =>
        {
            var path = Path.Combine(root, "sample.bin");
            await Assert.That(() => provider.GetFileLength(path)).Throws<FileNotFoundException>();
            await provider.WriteAllBytesAsync(path, [1, 2, 3]);
            await Assert.That(provider.GetFileLength(path)).IsEqualTo(3L);
            using (provider.Open(path, FileMode.Open, FileAccess.Read))
            {
                await Assert.That(provider.GetFileLength(path)).IsEqualTo(3L);
                if (provider is InMemoryFileSystemProvider)
                {
                    await Assert.That(() => provider.ReadAllBytesAsync(path)).Throws<IOException>();
                    await Assert.That(() => provider.OpenRead(path)).Throws<IOException>();
                    await Assert.That(() => provider.Open(path, FileMode.Open, FileAccess.Read)).Throws<IOException>();
                }
            }

            await Assert.That(provider.GetFileLength(path)).IsEqualTo(3L);
            await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo((byte[]) [1, 2, 3]);
            using var retry = provider.Open(path, FileMode.Open, FileAccess.Read);
            await Assert.That(retry.Length).IsEqualTo(3L);
        });

    [Test]
    [MatrixDataSource]
    public Task EnumerationMatchesWildcardAndRespectsPrefix(
        [Matrix("", ".")] string pattern,
        [Matrix(SearchOption.TopDirectoryOnly, SearchOption.AllDirectories)] SearchOption depth) =>
        WithBothProviders(async (provider, root) =>
        {
            var child = Path.Combine(root, "child");
            provider.CreateDirectory(Path.Combine(child, "nested"));
            await provider.WriteAllTextAsync(Path.Combine(root, "first.txt"), "");
            await provider.WriteAllTextAsync(Path.Combine(child, "second.txt"), "");
            await provider.WriteAllTextAsync(Path.Combine(child, "other.bin"), "");

            await Assert.That(provider.EnumerateFiles(root, pattern, depth))
                .IsEquivalentTo(provider.EnumerateFiles(root, "*", depth));
            await Assert.That(provider.EnumerateDirectories(root, pattern, depth))
                .IsEquivalentTo(provider.EnumerateDirectories(root, "*", depth));

            var prefix = "child" + Path.DirectorySeparatorChar;
            await Assert.That(provider.EnumerateDirectories(root, prefix + pattern, depth))
                .IsEquivalentTo(provider.EnumerateDirectories(child, "*", depth));
            await Assert.That(provider.EnumerateFiles(root, prefix + pattern, depth))
                .IsEquivalentTo(provider.EnumerateFiles(child, "*", depth));
            await Assert.That(provider.EnumerateFiles(root, Path.Combine("child", "*.txt"), depth))
                .IsEquivalentTo([Path.Combine(child, "second.txt")]);
        });

    [Test]
    [MatrixDataSource]
    public Task QuestionMarksMatchUpToTheExtension(
        [Matrix(false, true)] bool directories,
        [Matrix(SearchOption.TopDirectoryOnly, SearchOption.AllDirectories)] SearchOption depth) =>
        WithBothProviders(async (provider, root) =>
        {
            var child = Path.Combine(root, "child");
            var nested = Path.Combine(child, "nested");
            provider.CreateDirectory(nested);
            foreach (var folder in new[] { child, nested })
            {
                foreach (var name in new[] { "a.txt", "ab.txt", "abc.txt", "a.bin", "abcd.txt" })
                {
                    var path = Path.Combine(folder, name);
                    if (directories)
                    {
                        provider.CreateDirectory(path);
                    }
                    else
                    {
                        await provider.WriteAllTextAsync(path, "");
                    }
                }
            }

            string[] folders = depth == SearchOption.AllDirectories ? [child, nested] : [child];
            async Task Check(string pattern, params string[] names)
            {
                var expected = folders.SelectMany(folder => names.Select(name => Path.Combine(folder, name))).ToArray();
                foreach (var (start, search) in new[] { (child, pattern), (root, Path.Combine("child", pattern)) })
                {
                    var entries = directories
                        ? provider.EnumerateDirectories(start, search, depth)
                        : provider.EnumerateFiles(start, search, depth);
                    await Assert.That(entries).IsEquivalentTo(expected);
                }
            }

            await Check("a?.txt", "a.txt", "ab.txt");
            await Check("a??.txt", "a.txt", "ab.txt", "abc.txt");
            await Check("ab.txt", "ab.txt");
            await Check("*.bin", "a.bin");
        });

    [Test]
    public Task UnixSearchTreatsWin32WildcardTokensAsLiterals() =>
        WithBothProviders(async (provider, root) =>
        {
            if (OperatingSystem.IsWindows())
            {
                Skip.Test("These characters are reserved on Windows.");
            }

            string[] names = ["a>.txt", "a<.txt", "a\".txt", @"a\b.txt", "ab.txt"];
            foreach (var name in names)
            {
                await provider.WriteAllTextAsync(Path.Combine(root, name), "");
            }

            foreach (var name in names)
            {
                await Assert.That(provider.EnumerateFiles(root, name, SearchOption.TopDirectoryOnly))
                    .IsEquivalentTo([Path.Combine(root, name)]);
            }
        });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task MissingAttributesReturnMinusOne(bool missingParent) =>
        WithBothProviders(async (provider, root) =>
        {
            var parent = missingParent ? Path.Combine(root, "absent") : root;
            var path = Path.Combine(parent, "file");
            await Assert.That(provider.GetAttributes(path)).IsEqualTo((FileAttributes) (-1));
            await Assert.That(provider.DirectoryExists(parent)).IsEqualTo(!missingParent);
            await Assert.That(provider.DirectoryExists(path)).IsFalse();
            await Assert.That(provider.FileExists(path)).IsFalse();
        });

    [Test]
    public Task DeleteFileRequiresAnExistingParentOnly() =>
        WithBothProviders(async (provider, root) =>
        {
            var path = Path.Combine(root, "file");
            var nested = Path.Combine(path, "child");
            await Assert.That(() => provider.DeleteFile(nested)).Throws<DirectoryNotFoundException>();
            await Assert.That(provider.DirectoryExists(path)).IsFalse();

            provider.DeleteFile(path);
            await Assert.That(provider.DirectoryExists(path)).IsFalse();
            await Assert.That(provider.FileExists(path)).IsFalse();

            await provider.WriteAllTextAsync(path, "original");
            provider.DeleteFile(path);
            await Assert.That(provider.FileExists(path)).IsFalse();
        });

    [Test]
    [MatrixDataSource]
    public Task TextWritesMatchDisk(
        [Matrix(false, true)] bool append,
        [Matrix(false, true)] bool exists,
        [Matrix(null, "", "café")] string? contents,
        [Matrix(false, true)] bool cancelled) =>
        WithBothProviders(async (provider, root) =>
        {
            var path = Path.Combine(root, "text");
            if (exists)
            {
                await provider.WriteAllTextAsync(path, "abc");
            }

            var token = new CancellationToken(cancelled);
            Task WriteAsync() => append
                ? provider.AppendAllTextAsync(path, contents!, token)
                : provider.WriteAllTextAsync(path, contents!, token);

            if (cancelled)
            {
                await Assert.That(WriteAsync).Throws<OperationCanceledException>();
            }
            else
            {
                await WriteAsync();
            }

            await Assert.That(provider.FileExists(path)).IsEqualTo(exists || !cancelled);
            if (exists || !cancelled)
            {
                var prefix = exists && (append || cancelled) ? "abc" : "";
                var expected = prefix + (cancelled ? "" : contents);
                var bytes = await provider.ReadAllBytesAsync(path);
                await Assert.That(bytes.SequenceEqual(Encoding.UTF8.GetBytes(expected))).IsTrue();
            }
        });

    private static async Task WithBothProviders(Func<IFileSystemProvider, string, Task> check)
    {
        foreach (var provider in new IFileSystemProvider[] { SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider() })
        {
            var root = Path.Combine(provider.GetTempPath(), Path.GetRandomFileName());
            provider.CreateDirectory(root);
            try
            {
                await check(provider, root);
            }
            finally
            {
                provider.DeleteDirectory(root, recursive: true);
            }
        }
    }
}
