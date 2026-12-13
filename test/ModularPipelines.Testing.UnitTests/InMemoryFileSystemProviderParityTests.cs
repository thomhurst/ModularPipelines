using ModularPipelines.FileSystem;

namespace ModularPipelines.Testing.UnitTests;

public class InMemoryFileSystemProviderParityTests
{
    private static readonly DateTime OriginalTime = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments("", -1, false)]
    [Arguments("", -1, true)]
    [Arguments("abc", -1, false)]
    [Arguments("abc", -1, true)]
    [Arguments("abc", 0, false)]
    [Arguments("abc", 0, true)]
    public async Task InvalidAppendArgumentsPreserveStreamState(string initial, int value, bool setLength)
    {
        IFileSystemProvider[] providers = [SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider()];
        foreach (var provider in providers)
        {
            var path = Path.Combine(provider.GetTempPath(), Path.GetRandomFileName());
            try
            {
                await provider.WriteAllTextAsync(path, initial);
                using (var stream = provider.Open(path, FileMode.Append, FileAccess.Write))
                {
                    Action change = setLength ? () => stream.SetLength(value) : () => stream.Position = value;
                    if (value < 0)
                    {
                        await Assert.That(change).Throws<ArgumentOutOfRangeException>();
                    }
                    else
                    {
                        await Assert.That(change).Throws<IOException>();
                    }

                    await Assert.That(stream.Position).IsEqualTo((long) initial.Length);
                    await Assert.That(stream.Length).IsEqualTo((long) initial.Length);
                    stream.WriteByte((byte) 'x');
                }

                await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo(initial + "x");
            }
            finally
            {
                provider.DeleteFile(path);
            }
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task EmptyWritePastEndPreservesLength(
        [Matrix(false, true)] bool writeFirst,
        [Matrix(false, true)] bool useArray,
        [Matrix(false, true)] bool useAsync,
        [Matrix(false, true)] bool writeAfter)
    {
        IFileSystemProvider[] providers = [SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider()];
        foreach (var provider in providers)
        {
            var path = Path.Combine(provider.GetTempPath(), Path.GetRandomFileName());
            try
            {
                await provider.WriteAllBytesAsync(path, [1, 2, 3]);
                using (var stream = provider.Open(path, FileMode.Open, FileAccess.Write))
                {
                    if (writeFirst)
                    {
                        stream.WriteByte(65);
                    }

                    stream.Position = 8;
                    switch (useArray, useAsync)
                    {
                        case (true, false):
                            stream.Write([], 0, 0);
                            break;
                        case (false, false):
                            stream.Write(ReadOnlySpan<byte>.Empty);
                            break;
                        case (true, true):
                            await stream.WriteAsync([], 0, 0);
                            break;
                        case (false, true):
                            await stream.WriteAsync(ReadOnlyMemory<byte>.Empty);
                            break;
                    }

                    await Assert.That(stream.Position).IsEqualTo(8L);
                    await Assert.That(stream.Length).IsEqualTo(3L);
                    if (writeAfter)
                    {
                        stream.Write([9], 0, 1);
                    }
                }

                byte first = writeFirst ? (byte) 65 : (byte) 1;
                byte[] expected = writeAfter ? [first, 2, 3, 0, 0, 0, 0, 0, 9] : [first, 2, 3];
                await Assert.That(provider.GetFileLength(path)).IsEqualTo(expected.LongLength);
                await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(expected);
            }
            finally
            {
                provider.DeleteFile(path);
            }
        }
    }

    [Test]
    public async Task EmptyWritesStillValidateArgumentsAccessAndCancellation()
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "validation.bin");
        var stream = provider.Open(path, FileMode.Create, FileAccess.Write);
        using (stream)
        {
            stream.Position = 8;
            await Assert.That(() => stream.Write(null!, 0, 0)).Throws<ArgumentNullException>();
            await Assert.That(() => stream.Write([], 1, 0)).Throws<ArgumentOutOfRangeException>();
            var cancelled = new CancellationToken(canceled: true);
            await Assert.That(stream.WriteAsync([], 0, 0, cancelled).IsCanceled).IsTrue();
            await Assert.That(stream.WriteAsync(ReadOnlyMemory<byte>.Empty, cancelled).IsCanceled).IsTrue();
        }

        await Assert.That(() => stream.Write([], 0, 0)).Throws<ObjectDisposedException>();
        await Assert.That(() => stream.Write(ReadOnlySpan<byte>.Empty)).Throws<ObjectDisposedException>();
        using var readOnly = provider.Open(path, FileMode.Open, FileAccess.Read);
        await Assert.That(() => readOnly.Write([], 0, 0)).Throws<NotSupportedException>();
        await Assert.That(() => readOnly.Write(ReadOnlySpan<byte>.Empty)).Throws<NotSupportedException>();
    }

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

    [Test]
    public Task NullByteWritePreservesExistingFile() =>
        ForEachProvider(async (provider, path) =>
        {
            await provider.WriteAllBytesAsync(path, [1, 2, 3]);

            await Assert.That(() => provider.WriteAllBytesAsync(path, null!)).ThrowsExactly<ArgumentNullException>();
            await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(new byte[] { 1, 2, 3 });
        });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task FlushPublishesLengthWithoutReleasingWriter(bool useAsync) =>
        ForEachProvider(async (provider, path) =>
        {
            using (var stream = provider.Create(path))
            {
                async Task CheckFlush(long expectedLength)
                {
                    if (useAsync)
                    {
                        await stream.FlushAsync();
                    }
                    else
                    {
                        stream.Flush();
                    }

                    await Assert.That(provider.GetFileLength(path)).IsEqualTo(expectedLength);
                    await Assert.That(() => provider.OpenRead(path).Dispose()).Throws<IOException>();
                }

                stream.WriteByte(1);
                await CheckFlush(1);
                stream.WriteByte(2);
                await CheckFlush(2);
                stream.SetLength(1);
                await CheckFlush(1);
                stream.WriteByte(3);
            }

            await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(new byte[] { 1, 3 });
        });

    [Test]
    public Task DisposedReaderRejectsWritesWithObjectDisposedException() =>
        ForEachProvider(async (provider, path) =>
        {
            await provider.WriteAllBytesAsync(path, [1]);
            using var reader = provider.OpenRead(path);
            await Assert.That(() => reader.WriteByte(2)).ThrowsExactly<NotSupportedException>();

            reader.Dispose();
            await Assert.That(() => reader.WriteByte(2)).ThrowsExactly<ObjectDisposedException>();
        });

    [Test]
    public Task InvalidSeekOriginPreservesPositionAndContents() =>
        ForEachProvider(async (provider, path) =>
        {
            using (var stream = provider.Create(path))
            {
                stream.WriteByte(1);
                await Assert.That(() => stream.Seek(0, (SeekOrigin) 99)).ThrowsExactly<ArgumentException>();
                await Assert.That(stream.Position).IsEqualTo(1L);
                stream.WriteByte(2);
            }

            await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(new byte[] { 1, 2 });
        });

    private static async Task ForEachProvider(Func<IFileSystemProvider, string, Task> check)
    {
        IFileSystemProvider[] providers = [SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider()];
        foreach (var provider in providers)
        {
            var path = Path.Combine(provider.GetTempPath(), Path.GetRandomFileName());
            try
            {
                await check(provider, path);
            }
            finally
            {
                provider.DeleteFile(path);
            }
        }
    }
}
