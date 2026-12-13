using ModularPipelines.FileSystem;

namespace ModularPipelines.Testing.UnitTests;

public class InMemoryFileSystemProviderAsyncValidationTests
{
    [Test]
    [MatrixDataSource]
    public async Task ReadLinesChecksCancellationBeforeOpeningFile(
        [Matrix(false, true)] bool withCancellation,
        [Matrix(false, true)] bool exclusive)
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "lines.txt");
        using var writer = exclusive ? provider.Open(path, FileMode.Create, FileAccess.Write) : null;
        var token = new CancellationToken(canceled: true);
        var lines = withCancellation
            ? provider.ReadLinesAsync(path).WithCancellation(token)
            : provider.ReadLinesAsync(path, token).ConfigureAwait(false);
        await using var enumerator = lines.GetAsyncEnumerator();

        await Assert.That(async () => await enumerator.MoveNextAsync()).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ReadLinesOpensFileOnFirstMoveNext()
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "lines.txt");
        await using var enumerator = provider.ReadLinesAsync(path).GetAsyncEnumerator();

        await provider.WriteAllTextAsync(path, "first\nsecond");
        await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        await Assert.That(enumerator.Current).IsEqualTo("first");
        await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        await Assert.That(enumerator.Current).IsEqualTo("second");
        await Assert.That(await enumerator.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task ReadLinesReportsLookupErrorsWithoutCancellation()
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "lines.txt");
        await using var missing = provider.ReadLinesAsync(path).GetAsyncEnumerator();
        await Assert.That(() => missing.MoveNextAsync().AsTask()).Throws<FileNotFoundException>();

        using var writer = provider.Open(path, FileMode.Create, FileAccess.Write);
        await using var held = provider.ReadLinesAsync(path).GetAsyncEnumerator();
        await Assert.That(() => held.MoveNextAsync().AsTask()).Throws<IOException>();
    }

    [Test]
    public async Task NullBytesAreRejectedBeforeDestinationLookup()
    {
        IFileSystemProvider[] providers = [SystemFileSystemProvider.Instance, new InMemoryFileSystemProvider()];
        foreach (var provider in providers)
        {
            var parent = Path.Combine(provider.GetTempPath(), Path.GetRandomFileName());
            var path = Path.Combine(parent, "bytes.bin");
            await Assert.That(() => provider.WriteAllBytesAsync(path, null!)).Throws<ArgumentNullException>();
            await Assert.That(provider.DirectoryExists(parent)).IsFalse();

            provider.CreateDirectory(parent);
            try
            {
                await Assert.That(() => provider.WriteAllBytesAsync(path, null!)).Throws<ArgumentNullException>();
                await Assert.That(provider.FileExists(path)).IsFalse();

                byte[] original = [1, 2];
                await provider.WriteAllBytesAsync(path, original);
                await Assert.That(() => provider.WriteAllBytesAsync(path, null!)).Throws<ArgumentNullException>();
                await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(original);
            }
            finally
            {
                provider.DeleteDirectory(parent, recursive: true);
            }
        }
    }

    [Test]
    public async Task WriteAllBytesHonorsCancellationAndAllowsEmptyWrites()
    {
        var provider = new InMemoryFileSystemProvider();
        var path = Path.Combine(provider.GetTempPath(), "bytes.bin");
        byte[] original = [1, 2];
        await provider.WriteAllBytesAsync(path, original);
        var token = new CancellationToken(canceled: true);
        await Assert.That(() => provider.WriteAllBytesAsync(path, [], token)).Throws<OperationCanceledException>();
        await Assert.That(await provider.ReadAllBytesAsync(path)).IsEquivalentTo(original);

        await provider.WriteAllBytesAsync(path, []);
        await Assert.That(await provider.ReadAllBytesAsync(path)).IsEmpty();
    }
}
