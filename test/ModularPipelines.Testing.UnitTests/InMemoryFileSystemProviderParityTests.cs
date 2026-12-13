using ModularPipelines.FileSystem;

namespace ModularPipelines.Testing.UnitTests;

public class InMemoryFileSystemProviderParityTests
{
    private static readonly DateTime OriginalTime = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClosingUnchangedWritableStreamPreservesFile(bool readAndSeek)
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "unchanged.txt");
        await provider.WriteAllTextAsync(path, "original");
        provider.SetLastWriteTimeUtc(path, OriginalTime);

        using (var stream = provider.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            if (readAndSeek)
            {
                stream.Seek(1, SeekOrigin.Begin);
                await Assert.That(stream.ReadByte()).IsEqualTo((int) 'r');
            }
        }

        await Assert.That(provider.GetLastWriteTimeUtc(path)).IsEqualTo(OriginalTime);
        await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo("original");
        using var reopened = provider.Open(path, FileMode.Open, FileAccess.Write);
        await Assert.That(reopened.CanWrite).IsTrue();
    }

    [Test]
    [Arguments(FileMode.Open, "Original")]
    [Arguments(FileMode.Truncate, "")]
    public async Task WritingOrTruncatingUpdatesFile(FileMode mode, string expected)
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "changed.txt");
        await provider.WriteAllTextAsync(path, "original");
        provider.SetLastWriteTimeUtc(path, OriginalTime);

        await using (var stream = provider.Open(path, mode, FileAccess.Write))
        {
            if (mode == FileMode.Open)
            {
                await stream.WriteAsync("O"u8.ToArray());
            }
        }

        await Assert.That(provider.GetLastWriteTimeUtc(path)).IsGreaterThan(OriginalTime);
        await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true, "orig")]
    [Arguments(false, "original")]
    public async Task LengthChangeOrSameByteWriteUpdatesTimestamp(bool shorten, string expected)
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "modified.txt");
        await provider.WriteAllTextAsync(path, "original");
        provider.SetLastWriteTimeUtc(path, OriginalTime);

        using (var stream = provider.Open(path, FileMode.Open, FileAccess.Write))
        {
            if (shorten)
            {
                stream.SetLength(4);
            }
            else
            {
                stream.WriteByte((byte) 'o');
            }
        }

        await Assert.That(provider.GetLastWriteTimeUtc(path)).IsGreaterThan(OriginalTime);
        await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo(expected);
    }

    [Test]
    [MatrixDataSource]
    public async Task NullLinesLeaveTargetUnchanged([Matrix(false, true)] bool append, [Matrix(false, true)] bool exists)
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "lines.txt");
        if (exists)
        {
            await provider.WriteAllTextAsync(path, "original");
            provider.SetLastWriteTimeUtc(path, OriginalTime);
        }

        var exception = await Assert.That(() => append
            ? provider.AppendAllLinesAsync(path, null!)
            : provider.WriteAllLinesAsync(path, null!)).Throws<ArgumentNullException>();

        await Assert.That(exception!.ParamName).IsEqualTo("contents");
        await Assert.That(provider.FileExists(path)).IsEqualTo(exists);
        if (exists)
        {
            await Assert.That(provider.GetLastWriteTimeUtc(path)).IsEqualTo(OriginalTime);
            await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo("original");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyLineSequenceOnlyTruncatesOnOverwrite(bool append)
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "empty.txt");
        await provider.WriteAllTextAsync(path, "original");
        provider.SetLastWriteTimeUtc(path, OriginalTime);

        if (append)
        {
            await provider.AppendAllLinesAsync(path, []);
            await Assert.That(provider.GetLastWriteTimeUtc(path)).IsEqualTo(OriginalTime);
        }
        else
        {
            await provider.WriteAllLinesAsync(path, []);
        }

        await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo(append ? "original" : "");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NullSearchPatternThrowsAtCallTime(bool directories)
    {
        IFileSystemProvider[] providers = [SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider()];
        foreach (var provider in providers)
        {
            var root = provider.GetTempPath();
            var exception = await Assert.That(() => directories
                ? provider.EnumerateDirectories(root, null!, SearchOption.TopDirectoryOnly)
                : provider.EnumerateFiles(root, null!, SearchOption.TopDirectoryOnly)).Throws<ArgumentNullException>();

            await Assert.That(exception!.ParamName).IsEqualTo("searchPattern");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SearchPatternsMustBeRelative(bool directories)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "root");
            var sibling = Path.Combine(temp.FullName, "sibling");
            IFileSystemProvider[] providers = [SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider()];
            foreach (var provider in providers)
            {
                provider.CreateDirectory(sibling);
                provider.CreateDirectory(Path.Combine(sibling, "folder"));
                await provider.WriteAllTextAsync(Path.Combine(sibling, "file.txt"), "");
                var assets = Path.Combine(root, "assets");
                provider.CreateDirectory(Path.Combine(assets, "folder"));
                await provider.WriteAllTextAsync(Path.Combine(assets, "file.txt"), "");

                string[] Search(string pattern) => directories
                    ? provider.EnumerateDirectories(root, pattern, SearchOption.TopDirectoryOnly).ToArray()
                    : provider.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly).ToArray();

                await Assert.That(() => Search(Path.Combine(sibling, "*"))).Throws<ArgumentException>();
                var relative = Path.Combine("assets", directories ? "*" : "*.txt");
                await Assert.That(Search(relative).Single()).IsEqualTo(Path.Combine(assets, directories ? "folder" : "file.txt"));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
