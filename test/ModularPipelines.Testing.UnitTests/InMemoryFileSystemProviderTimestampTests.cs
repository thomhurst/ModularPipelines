using ModularPipelines.FileSystem;

namespace ModularPipelines.Testing.UnitTests;

public class InMemoryFileSystemProviderTimestampTests
{
    private static readonly DateTime Timestamp = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingTimestampsMatchDiskWithoutCreatingAnEntry(bool deleted)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "missing.txt");
            var disk = SystemFileSystemProvider.Instance;
            var memory = new InMemoryFileSystemProvider();
            memory.CreateDirectory(root.FullName);
            if (deleted)
            {
                foreach (var provider in new IFileSystemProvider[] { disk, memory })
                {
                    await provider.WriteAllTextAsync(path, "data");
                    provider.DeleteFile(path);
                }
            }

            await AssertUtc(disk.GetCreationTimeUtc(path), memory.GetCreationTimeUtc(path));
            await AssertUtc(disk.GetLastWriteTimeUtc(path), memory.GetLastWriteTimeUtc(path));
            await AssertUtc(disk.GetLastAccessTimeUtc(path), memory.GetLastAccessTimeUtc(path));
            await Assert.That(memory.FileExists(path)).IsFalse();
            await Assert.That(memory.DirectoryExists(path)).IsFalse();
            await Assert.That(() => memory.SetCreationTimeUtc(path, Timestamp)).Throws<FileNotFoundException>();
            await Assert.That(() => memory.SetLastWriteTimeUtc(path, Timestamp)).Throws<FileNotFoundException>();
            await Assert.That(() => memory.SetLastAccessTimeUtc(path, Timestamp)).Throws<FileNotFoundException>();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExistingEntriesRetainDistinctTimestamps(bool directory)
    {
        var memory = new InMemoryFileSystemProvider();
        var path = Path.Combine(memory.GetTempPath(), "entry");
        if (directory)
        {
            memory.CreateDirectory(path);
        }
        else
        {
            await memory.WriteAllTextAsync(path, "data");
        }

        memory.SetCreationTimeUtc(path, Timestamp);
        memory.SetLastWriteTimeUtc(path, Timestamp.AddDays(1));
        memory.SetLastAccessTimeUtc(path, Timestamp.AddDays(2));
        await AssertUtc(Timestamp, memory.GetCreationTimeUtc(path));
        await AssertUtc(Timestamp.AddDays(1), memory.GetLastWriteTimeUtc(path));
        await AssertUtc(Timestamp.AddDays(2), memory.GetLastAccessTimeUtc(path));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CopyPreservesLastWriteTimeLikeDisk(bool overwrite)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(root.FullName, "source.txt");
            var target = Path.Combine(root.FullName, "target.txt");
            var disk = SystemFileSystemProvider.Instance;
            var memory = new InMemoryFileSystemProvider();
            foreach (var provider in new IFileSystemProvider[] { disk, memory })
            {
                provider.CreateDirectory(root.FullName);
                await provider.WriteAllTextAsync(source, "source");
                provider.SetLastWriteTimeUtc(source, Timestamp);
                if (overwrite)
                {
                    await provider.WriteAllTextAsync(target, "old");
                    provider.SetLastWriteTimeUtc(target, Timestamp.AddDays(1));
                    await Assert.That(() => provider.CopyFile(source, target, false)).Throws<IOException>();
                    await AssertUtc(Timestamp.AddDays(1), provider.GetLastWriteTimeUtc(target));
                }

                provider.CopyFile(source, target, overwrite);
            }

            await AssertUtc(Timestamp, disk.GetLastWriteTimeUtc(target));
            await AssertUtc(disk.GetLastWriteTimeUtc(target), memory.GetLastWriteTimeUtc(target));
            memory.SetLastWriteTimeUtc(target, Timestamp.AddDays(2));
            await AssertUtc(Timestamp, memory.GetLastWriteTimeUtc(source));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FreshCopyPreservesReadOnlyLikeDisk(bool readOnly)
    {
        var root = Directory.CreateTempSubdirectory();
        var source = Path.Combine(root.FullName, "source.txt");
        var target = Path.Combine(root.FullName, "target.txt");
        try
        {
            foreach (var provider in new IFileSystemProvider[] { SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider() })
            {
                provider.CreateDirectory(root.FullName);
                await provider.WriteAllTextAsync(source, "data");
                provider.SetLastWriteTimeUtc(source, Timestamp);
                if (readOnly)
                {
                    provider.SetAttributes(source, FileAttributes.ReadOnly);
                }

                provider.CopyFile(source, target, overwrite: false);

                await Assert.That(provider.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)).IsEqualTo(readOnly);
                await Assert.That(await provider.ReadAllTextAsync(target)).IsEqualTo("data");
                await AssertUtc(Timestamp, provider.GetLastWriteTimeUtc(target));

                provider.SetAttributes(target, FileAttributes.Normal);
                await Assert.That(provider.GetAttributes(source).HasFlag(FileAttributes.ReadOnly)).IsEqualTo(readOnly);
                var before = provider.GetAttributes(target);
                await Assert.That(before.HasFlag(FileAttributes.ReadOnly)).IsFalse();
                await Assert.That(() => provider.CopyFile(source, target, overwrite: false)).Throws<IOException>();
                await Assert.That(provider.GetAttributes(target)).IsEqualTo(before);
            }
        }
        finally
        {
            foreach (var file in root.GetFiles())
            {
                file.IsReadOnly = false;
            }

            root.Delete(recursive: true);
        }
    }

    private static async Task AssertUtc(DateTime expected, DateTime actual)
    {
        await Assert.That(actual).IsEqualTo(expected);
        await Assert.That(actual.Kind).IsEqualTo(DateTimeKind.Utc);
    }
}
