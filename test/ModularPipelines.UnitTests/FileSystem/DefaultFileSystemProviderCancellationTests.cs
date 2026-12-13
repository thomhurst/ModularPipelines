using System.Text;
using ModularPipelines.FileSystem;

namespace ModularPipelines.UnitTests.FileSystem;

public class DefaultFileSystemProviderCancellationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Null_Bytes_Do_Not_Open_Destination(bool exists)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.bin");
        byte[] original = [0, 127, 255];
        if (exists)
        {
            await File.WriteAllBytesAsync(path, original);
        }

        var provider = new PrimitiveFileSystemProvider();
        IFileSystemProvider fileSystem = provider;

        var exception = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            fileSystem.WriteAllBytesAsync(path, null!));

        await Assert.That(exception?.ParamName).IsEqualTo("contents");
        await Assert.That(provider.OpenCount).IsEqualTo(0);
        await Assert.That(File.Exists(path)).IsEqualTo(exists);
        if (exists)
        {
            await Assert.That(await File.ReadAllBytesAsync(path)).IsEquivalentTo(original);
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task Canceled_Read_Does_Not_Open_Source(
        [Matrix("text", "bytes", "lines", "with-cancellation")] string operation,
        [Matrix(false, true)] bool exists)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "source.txt");
        if (exists)
        {
            await File.WriteAllTextAsync(path, "first");
        }

        var provider = new PrimitiveFileSystemProvider();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ReadAsync(provider, path, operation, new CancellationToken(canceled: true)));

        await Assert.That(provider.OpenCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("text")]
    [Arguments("bytes")]
    [Arguments("lines")]
    public async Task Uncanceled_Read_Reports_Missing_File(string operation)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "missing.txt");

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            ReadAsync(new PrimitiveFileSystemProvider(), path, operation, CancellationToken.None));
    }

    [Test]
    public async Task Uncanceled_Read_Returns_Contents_And_Opens_Lines_Lazily()
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "source.txt");
        const string contents = "first\nsecond";
        await File.WriteAllTextAsync(path, contents);
        var primitive = new PrimitiveFileSystemProvider();
        IFileSystemProvider provider = primitive;

        await using var lines = provider.ReadLinesAsync(path).GetAsyncEnumerator();
        await Assert.That(primitive.OpenCount).IsEqualTo(0);
        await Assert.That(await lines.MoveNextAsync()).IsTrue();
        await Assert.That(primitive.OpenCount).IsEqualTo(1);
        await Assert.That(lines.Current).IsEqualTo("first");
        await Assert.That(await lines.MoveNextAsync()).IsTrue();
        await Assert.That(lines.Current).IsEqualTo("second");
        await Assert.That(await lines.MoveNextAsync()).IsFalse();

        await Assert.That(await provider.ReadAllTextAsync(path)).IsEqualTo(contents);
        await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(Encoding.UTF8.GetBytes(contents));
    }

    private static Task ReadAsync(
        IFileSystemProvider provider,
        string path,
        string operation,
        CancellationToken cancellationToken) =>
        operation switch
        {
            "text" => provider.ReadAllTextAsync(path, cancellationToken),
            "bytes" => provider.ReadAllBytesAsync(path, cancellationToken),
            "lines" => ReadFirstLineAsync(provider.ReadLinesAsync(path, cancellationToken)),
            "with-cancellation" => ReadFirstLineAsync(provider.ReadLinesAsync(path), cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

    private static async Task ReadFirstLineAsync(
        IAsyncEnumerable<string> lines, CancellationToken cancellationToken = default)
    {
        await using var enumerator = lines.WithCancellation(cancellationToken).GetAsyncEnumerator();
        await enumerator.MoveNextAsync();
    }

    [Test]
    [MatrixDataSource]
    public async Task Canceled_Write_Does_Not_Open_Destination(
        [Matrix("text", "bytes", "lines", "empty-text", "empty-bytes", "empty-lines", "append-text", "append-lines", "append-empty-text", "append-empty-lines")] string operation,
        [Matrix(false, true)] bool exists,
        [Matrix(false, true)] bool useFilePath)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.txt");
        if (exists)
        {
            await File.WriteAllTextAsync(path, "preserved");
        }

        var provider = new PrimitiveFileSystemProvider();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            WriteAsync(provider, path, operation, useFilePath, cancellation.Token));

        await Assert.That(provider.OpenCount).IsEqualTo(0);
        await Assert.That(File.Exists(path)).IsEqualTo(exists);
        if (exists)
        {
            await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("preserved");
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task Uncanceled_Write_Writes_Expected_Contents(
        [Matrix("text", "bytes", "lines", "empty-text", "empty-bytes", "empty-lines", "append-text", "append-lines", "append-empty-text", "append-empty-lines")] string operation,
        [Matrix(false, true)] bool exists,
        [Matrix(false, true)] bool useFilePath)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.txt");
        if (exists)
        {
            await File.WriteAllTextAsync(path, "preserved");
        }

        var provider = new PrimitiveFileSystemProvider();
        using var cancellation = new CancellationTokenSource();

        await WriteAsync(provider, path, operation, useFilePath, cancellation.Token);

        var expected = operation.Contains("empty", StringComparison.Ordinal) ? string.Empty : "replacement";
        if (operation is "lines" or "append-lines")
        {
            expected += Environment.NewLine;
        }

        if (exists && operation.StartsWith("append", StringComparison.Ordinal))
        {
            expected = "preserved" + expected;
        }

        await Assert.That(provider.OpenCount).IsEqualTo(1);
        await Assert.That(await File.ReadAllBytesAsync(path)).IsEquivalentTo(Encoding.UTF8.GetBytes(expected));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Line_Write_Observes_Cancellation_During_Enumeration(bool append)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.txt");
        IFileSystemProvider provider = new PrimitiveFileSystemProvider();
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(() => append
            ? provider.AppendAllLinesAsync(path, Lines(), cancellation.Token)
            : provider.WriteAllLinesAsync(path, Lines(), cancellation.Token));

        IEnumerable<string> Lines()
        {
            yield return "first";
            cancellation.Cancel();
            yield return "second";
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task Invalid_Write_Does_Not_Open_Destination(
        [Matrix("null-stream", "disposed", "write-only", "rewind", "null-lines", "append-null-lines")] string operation,
        [Matrix(false, true)] bool exists)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.txt");
        byte[] original = [0, 255, 42];
        if (exists)
        {
            await File.WriteAllBytesAsync(path, original);
        }

        var primitive = new PrimitiveFileSystemProvider();
        IFileSystemProvider provider = primitive;
        var file = new FilePath(path, provider);
        switch (operation)
        {
            case "null-stream":
                await Assert.ThrowsAsync<ArgumentNullException>(() => file.WriteAsync((Stream) null!));
                break;
            case "disposed":
                var disposed = new MemoryStream();
                disposed.Dispose();
                await Assert.ThrowsAsync<ArgumentException>(() => file.WriteAsync(disposed));
                break;
            case "write-only":
                await using (var input = File.OpenWrite(Path.Combine(temporary.Folder.Path, "input.txt")))
                {
                    await Assert.ThrowsAsync<ArgumentException>(() => file.WriteAsync(input));
                }

                break;
            case "rewind":
                using (var input = new FailingRewindStream())
                {
                    await Assert.ThrowsAsync<IOException>(() => file.WriteAsync(input));
                }

                break;
            case "null-lines":
                await Assert.ThrowsAsync<ArgumentNullException>(() => provider.WriteAllLinesAsync(path, null!));
                break;
            case "append-null-lines":
                await Assert.ThrowsAsync<ArgumentNullException>(() => provider.AppendAllLinesAsync(path, null!));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }

        await Assert.That(primitive.OpenCount).IsEqualTo(0);
        await Assert.That(File.Exists(path)).IsEqualTo(exists);
        if (exists)
        {
            var actual = await File.ReadAllBytesAsync(path);
            await Assert.That(actual.SequenceEqual(original)).IsTrue();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Stream_Write_Rewinds_Only_Seekable_Inputs(bool seekable)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.txt");
        var provider = new PrimitiveFileSystemProvider();
        var file = new FilePath(path, provider);
        using var input = new InputStream(seekable);
        input.ReadByte();

        await Assert.ThrowsAsync<OperationCanceledException>(() => file.WriteAsync(input, new CancellationToken(true)));
        await Assert.That(provider.OpenCount).IsEqualTo(0);
        await Assert.That(input.Position).IsEqualTo(1L);

        await file.WriteAsync(input);

        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(seekable ? "abc" : "bc");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Line_Write_Keeps_Lines_Written_Before_Enumeration_Fails(bool append)
    {
        await using var temporary = new TempFolder();
        var path = Path.Combine(temporary.Folder.Path, "destination.txt");
        await File.WriteAllTextAsync(path, "original");
        IFileSystemProvider provider = new PrimitiveFileSystemProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() => append
            ? provider.AppendAllLinesAsync(path, Lines())
            : provider.WriteAllLinesAsync(path, Lines()));

        var expected = (append ? "original" : "") + "first" + Environment.NewLine;
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(expected);

        static IEnumerable<string> Lines()
        {
            yield return "first";
            throw new InvalidOperationException();
        }
    }

    private sealed class InputStream(bool seekable) : MemoryStream("abc"u8.ToArray())
    {
        public override bool CanSeek => seekable;
    }

    private sealed class FailingRewindStream : MemoryStream
    {
        public override long Position
        {
            get => base.Position;
            set => throw new IOException();
        }
    }

    private static Task WriteAsync(
        IFileSystemProvider provider,
        string path,
        string operation,
        bool useFilePath,
        CancellationToken cancellationToken)
    {
        var file = new FilePath(path, provider);
        var text = operation.Contains("empty", StringComparison.Ordinal) ? string.Empty : "replacement";
        var bytes = Encoding.UTF8.GetBytes(text);
        string[] lines = text.Length == 0 ? [] : [text];

        return (operation, useFilePath) switch
        {
            ("text" or "empty-text", false) => provider.WriteAllTextAsync(path, text, cancellationToken),
            ("text" or "empty-text", true) => file.WriteAsync(text, cancellationToken),
            ("bytes" or "empty-bytes", false) => provider.WriteAllBytesAsync(path, bytes, cancellationToken),
            ("bytes" or "empty-bytes", true) => file.WriteAsync(bytes, cancellationToken),
            ("lines" or "empty-lines", false) => provider.WriteAllLinesAsync(path, lines, cancellationToken),
            ("lines" or "empty-lines", true) => file.WriteAsync(lines, cancellationToken),
            ("append-text" or "append-empty-text", false) => provider.AppendAllTextAsync(path, text, cancellationToken),
            ("append-text" or "append-empty-text", true) => file.AppendAsync(text, cancellationToken),
            ("append-lines" or "append-empty-lines", false) => provider.AppendAllLinesAsync(path, lines, cancellationToken),
            ("append-lines" or "append-empty-lines", true) => file.AppendAsync(lines, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    // Content methods deliberately inherit the default interface implementations.
    private sealed class PrimitiveFileSystemProvider : IFileSystemProvider
    {
        public int OpenCount { get; private set; }

        public Stream Open(string path, FileMode mode, FileAccess access)
        {
            OpenCount++;
            return new FileStream(path, mode, access);
        }

        public void DeleteFile(string path) => File.Delete(path);

        public void MoveFile(string sourcePath, string destinationPath) => File.Move(sourcePath, destinationPath);

        public bool FileExists(string path) => File.Exists(path);

        public void CreateDirectory(string path) => Directory.CreateDirectory(path);

        public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);

        public void MoveDirectory(string sourcePath, string destinationPath) => Directory.Move(sourcePath, destinationPath);

        public bool DirectoryExists(string path) => Directory.Exists(path);

        public IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) =>
            Directory.EnumerateFiles(path, searchPattern, searchOption);

        public IEnumerable<string> EnumerateDirectories(string path, string searchPattern, SearchOption searchOption) =>
            Directory.EnumerateDirectories(path, searchPattern, searchOption);

        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);

        public void SetAttributes(string path, FileAttributes attributes) => File.SetAttributes(path, attributes);

        public DateTime GetCreationTimeUtc(string path) => File.GetCreationTimeUtc(path);

        public void SetCreationTimeUtc(string path, DateTime creationTimeUtc) => File.SetCreationTimeUtc(path, creationTimeUtc);

        public DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(path);

        public void SetLastWriteTimeUtc(string path, DateTime lastWriteTimeUtc) => File.SetLastWriteTimeUtc(path, lastWriteTimeUtc);

        public DateTime GetLastAccessTimeUtc(string path) => File.GetLastAccessTimeUtc(path);

        public void SetLastAccessTimeUtc(string path, DateTime lastAccessTimeUtc) => File.SetLastAccessTimeUtc(path, lastAccessTimeUtc);
    }
}
