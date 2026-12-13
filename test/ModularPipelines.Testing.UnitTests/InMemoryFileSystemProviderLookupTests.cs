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
                await AssertMissingReads<DirectoryNotFoundException>(provider, path);
            }
            else
            {
                await AssertMissingReads<FileNotFoundException>(provider, path);
            }

            await Assert.That(provider.DirectoryExists(parent)).IsEqualTo(!missingParent);
            await Assert.That(provider.FileExists(path)).IsFalse();
            provider.CreateDirectory(parent);
            using var retry = provider.Open(path, FileMode.CreateNew, FileAccess.ReadWrite);
            await Assert.That(retry.Length).IsEqualTo(0L);
        });

    private static async Task AssertMissingReads<TException>(IFileSystemProvider provider, string path)
        where TException : IOException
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
