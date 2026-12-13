using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ModularPipelines.Logging;
using ModularPipelines.Serialization;

namespace ModularPipelines.FileSystem;

/// <summary>
/// Represents a file in the file system with extended functionality for pipeline operations.
/// </summary>
/// <remarks>
/// Relative paths passed to the constructor or an implicit string conversion use the process's
/// current directory, not the pipeline working directory. Paths capture the active module's
/// file-system provider, or the system provider outside a module scope. Use
/// <see cref="ModularPipelines.Context.IFilesContext.GetFile(string)"/> for pipeline-relative paths.
/// String destinations passed to copy or move methods also use the process's current directory;
/// resolve them through the files context first and pass the resulting absolute <see cref="Path"/>.
/// Equality requires the same provider instance and uses the platform's path comparison rules.
/// </remarks>
[JsonConverter(typeof(FilePathJsonConverter))]
public class FilePath : IEquatable<FilePath>
{
    [JsonIgnore]
    private readonly FileInfo _fileInfo;

    private readonly IFileSystemProvider _provider;

    internal IFileSystemProvider Provider => _provider;

    /// <summary>
    /// Creates a file path, resolving a relative path against the process's current directory.
    /// </summary>
    /// <param name="path">An absolute path or a path relative to the process's current directory.</param>
    public FilePath(string path) : this(new FileInfo(path), path, AmbientModuleOutputContext.CurrentFileSystemProvider)
    {
    }

    internal FilePath(FileInfo fileInfo) : this(fileInfo, fileInfo.FullName, AmbientModuleOutputContext.CurrentFileSystemProvider)
    {
    }

    internal FilePath(string path, IFileSystemProvider provider) : this(new FileInfo(path), path, provider)
    {
    }

    private FilePath(FileInfo fileInfo, string originalPath, IFileSystemProvider provider)
    {
        _fileInfo = fileInfo;
        OriginalPath = originalPath;
        _provider = provider;
    }

    /// <summary>
    /// Asynchronously reads the entire file as text. The reader detects the encoding
    /// from a byte order mark and uses UTF-8 if none is present.
    /// </summary>
    /// <param name="cancellationToken">A token used to cancel the read.</param>
    /// <returns>A task whose result is the file contents as a string.</returns>
    public Task<string> ReadAsync(CancellationToken cancellationToken = default)
    {
        LogFileOperation("Reading File: {Path}", this);

        return _provider.ReadAllTextAsync(Path, cancellationToken);
    }

    /// <inheritdoc cref="System.IO.File.ReadLinesAsync(string,System.Threading.CancellationToken)"/>
    public IAsyncEnumerable<string> ReadLinesAsync(CancellationToken cancellationToken = default)
    {
        LogFileOperation("Reading File: {Path}", this);

        return _provider.ReadLinesAsync(Path, cancellationToken);
    }

    public Task<byte[]> ReadBytesAsync(CancellationToken cancellationToken = default)
    {
        LogFileOperation("Reading File: {Path}", this);

        return _provider.ReadAllBytesAsync(Path, cancellationToken);
    }

    /// <summary>
    /// Opens a <see cref="Stream"/> on the current file with the specified access mode.
    /// </summary>
    /// <param name="fileAccess">The access mode for the file stream. Defaults to <see cref="FileAccess.ReadWrite"/>.</param>
    /// <returns>A <see cref="Stream"/> for the file.</returns>
    /// <remarks>
    /// <para>
    /// <strong>Important:</strong> The caller is responsible for disposing the returned <see cref="Stream"/>.
    /// Failure to dispose the stream will result in resource leaks and may prevent other operations on the file.
    /// </para>
    /// <para>
    /// Recommended usage with <c>await using</c> (async) or <c>using</c> (sync).
    /// </para>
    /// <example>
    /// <code>
    /// // Async usage (preferred)
    /// await using var stream = file.GetStream(FileAccess.Read);
    /// // Use the stream...
    ///
    /// // Sync usage
    /// using var stream = file.GetStream(FileAccess.Read);
    /// // Use the stream...
    /// </code>
    /// </example>
    /// </remarks>
    public Stream GetStream(FileAccess fileAccess = FileAccess.ReadWrite)
    {
        var fileMode = fileAccess switch
        {
            FileAccess.Read => FileMode.Open,
            FileAccess.Write => FileMode.Create,
            FileAccess.ReadWrite => FileMode.OpenOrCreate,
            _ => throw new ArgumentOutOfRangeException(nameof(fileAccess), fileAccess, null),
        };

        return _provider.Open(Path, fileMode, fileAccess);
    }

#pragma warning disable RS0026 // The v4 type rename intentionally preserves the established content-specific overloads.
    public Task WriteAsync(string contents, CancellationToken cancellationToken = default)
    {
        LogFileOperation("Writing to File: {Path}", this);

        return _provider.WriteAllTextAsync(Path, contents, cancellationToken);
    }

    public Task WriteAsync(byte[] contents, CancellationToken cancellationToken = default)
    {
        LogFileOperation("Writing to File: {Path}", this);

        return _provider.WriteAllBytesAsync(Path, contents, cancellationToken);
    }

    public Task WriteAsync(IEnumerable<string> contents, CancellationToken cancellationToken = default)
    {
        LogFileOperation("Writing to File: {Path}", this);

        return _provider.WriteAllLinesAsync(Path, contents, cancellationToken);
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> contents, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogFileOperation("Writing to File: {Path}", this);

        var fileStream = _provider.Create(Path);
        await using (fileStream.ConfigureAwait(false))
        {
            await fileStream.WriteAsync(contents, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task WriteAsync(Stream contents, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(contents);
        if (!contents.CanRead)
        {
            throw new ArgumentException("The source stream must be readable.", nameof(contents));
        }

        if (contents.CanSeek)
        {
            contents.Position = 0;
        }

        LogFileOperation("Writing to File: {Path}", this);
        var fileStream = _provider.Create(Path);
        await using (fileStream.ConfigureAwait(false))
        {
            await contents.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
        }
    }
#pragma warning restore RS0026

#pragma warning disable RS0026 // The v4 type rename intentionally preserves the established content-specific overloads.
    public Task AppendAsync(string contents, CancellationToken cancellationToken = default)
    {
        LogFileOperation("Appending to File: {Path}", this);

        return _provider.AppendAllTextAsync(Path, contents, cancellationToken);
    }

    public Task AppendAsync(IEnumerable<string> contents, CancellationToken cancellationToken = default)
    {
        LogFileOperation("Appending to File: {Path}", this);

        return _provider.AppendAllLinesAsync(Path, contents, cancellationToken);
    }
#pragma warning restore RS0026

    /// <inheritdoc cref="FileSystemInfo.Exists"/>
    public bool Exists => _provider.FileExists(Path);

    public bool Hidden => (Attributes & FileAttributes.Hidden) == FileAttributes.Hidden;

    /// <inheritdoc cref="FileSystemInfo.Name"/>
    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>
    /// Gets the file name without the directory or the final extension.
    /// For example, <c>archive.tar.gz</c> yields <c>archive.tar</c>.
    /// </summary>
    public string NameWithoutExtension => System.IO.Path.GetFileNameWithoutExtension(this);

    /// <inheritdoc cref="FileInfo.Directory"/>
    public FolderPath? Folder => System.IO.Path.GetDirectoryName(Path) is { } directory
        ? new FolderPath(directory, _provider)
        : null;

    /// <inheritdoc cref="FileSystemInfo.FullName"/>
    public string Path => _fileInfo.FullName;

    /// <summary>
    /// Gets the original path string that was used to construct this FilePath instance.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Path"/> which always returns the absolute path,
    /// this property preserves the original input (which may be relative).
    /// </remarks>
    public string OriginalPath { get; }

    public FilePath Create()
    {
        LogFileOperation("Creating File: {Path}", this);

        var fileStream = _provider.Create(Path);
        fileStream.Dispose();
        return this;
    }

    /// <summary>
    /// Asynchronously creates a new file at the current path.
    /// </summary>
    /// <param name="cancellationToken">Cancellation checked before creating or truncating the file.</param>
    /// <returns>This file instance for method chaining.</returns>
    public async Task<FilePath> CreateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogFileOperation("Creating File: {Path}", this);

        var fileStream = _provider.Create(Path);
        await fileStream.DisposeAsync().ConfigureAwait(false);
        return this;
    }

    /// <inheritdoc cref="FileSystemInfo.Attributes"/>
    public FileAttributes Attributes
    {
        get => _provider.GetAttributes(Path);
        set => _provider.SetAttributes(Path, value);
    }

    /// <inheritdoc cref="FileInfo.IsReadOnly"/>
    public bool IsReadOnly => (Attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly;

    /// <summary>Gets the creation time, normalized to UTC.</summary>
    public DateTimeOffset CreationTime => new(DateTime.SpecifyKind(_provider.GetCreationTimeUtc(Path), DateTimeKind.Utc));

    /// <summary>Gets the last write time, normalized to UTC.</summary>
    public DateTimeOffset LastWriteTime => new(DateTime.SpecifyKind(_provider.GetLastWriteTimeUtc(Path), DateTimeKind.Utc));

    /// <inheritdoc cref="FileSystemInfo.Extension"/>
    public string Extension => System.IO.Path.GetExtension(Path);

    /// <inheritdoc cref="System.IO.FileInfo.Length"/>
    public long Length => _provider.GetFileLength(Path);

    /// <inheritdoc cref="FileInfo.Delete"/>
    public void Delete()
    {
        LogFileOperation("Deleting File: {Path}", this);

        _provider.DeleteFile(Path);
    }

    /// <summary>
    /// Asynchronously deletes the file.
    /// </summary>
    /// <remarks>
    /// Uses thread pool offloading as no native async delete API exists in .NET.
    /// For true async I/O, consider using stream-based operations where available.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the file has been deleted.</returns>
    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        LogFileOperation("Deleting File: {Path}", this);

        return Task.Run(() => _provider.DeleteFile(Path), cancellationToken);
    }

    /// <inheritdoc cref="FileInfo.MoveTo(string)"/>
    /// <remarks>Relative destinations use the process's current directory, not the pipeline working directory.</remarks>
    public FilePath MoveTo(string path)
    {
        LogFileOperationWithDestination("Moving File: {Source} > {Destination}", this, path);

        _provider.MoveFile(Path, path);
        return new FilePath(path, _provider);
    }

    /// <summary>Moves the file to a folder using the same file-system provider.</summary>
    /// <param name="folder">The destination folder, bound to the same provider instance as this file.</param>
    /// <returns>A new FilePath instance at the destination path.</returns>
    /// <exception cref="ArgumentException">The folder uses a different file-system provider instance.</exception>
    public FilePath MoveTo(FolderPath folder)
    {
        ValidateDestinationProvider(folder);
        LogFileOperationWithDestination("Moving File: {Source} > {Destination}", this, folder);

        folder.Create();
        return MoveTo(_provider.Combine(folder.Path, Name));
    }

    /// <summary>
    /// Asynchronously moves the file to a new path.
    /// </summary>
    /// <remarks>
    /// Uses thread pool offloading as no native async move API exists in .NET.
    /// </remarks>
    /// <param name="path">The destination path. Relative paths use the process's current directory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A new FilePath instance at the destination path.</returns>
#pragma warning disable RS0026 // The v4 type rename intentionally preserves path- and folder-specific overloads.
    public Task<FilePath> MoveToAsync(string path, CancellationToken cancellationToken = default)
    {
        LogFileOperationWithDestination("Moving File: {Source} > {Destination}", this, path);

        return Task.Run(() =>
        {
            _provider.MoveFile(Path, path);
            return new FilePath(path, _provider);
        }, cancellationToken);
    }

    /// <summary>
    /// Asynchronously moves the file to a folder.
    /// </summary>
    /// <remarks>
    /// Uses thread pool offloading as no native async move API exists in .NET.
    /// </remarks>
    /// <param name="folder">The destination folder, bound to the same provider instance as this file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A new FilePath instance at the destination path.</returns>
    /// <exception cref="ArgumentException">The folder uses a different file-system provider instance.</exception>
    public async Task<FilePath> MoveToAsync(FolderPath folder, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDestinationProvider(folder);
        LogFileOperationWithDestination("Moving File: {Source} > {Destination}", this, folder);

        await folder.CreateAsync(cancellationToken).ConfigureAwait(false);
        return await MoveToAsync(_provider.Combine(folder.Path, Name), cancellationToken).ConfigureAwait(false);
    }
#pragma warning restore RS0026

    /// <summary>Copies the file to the destination path, overwriting any existing file.</summary>
    /// <param name="path">The destination path. Relative paths use the process's current directory.</param>
    /// <returns>A new <see cref="FilePath"/> for the copy using the same file-system provider.</returns>
    public FilePath CopyTo(string path)
    {
        LogFileOperationWithDestination("Copying File: {Source} > {Destination}", this, path);

        _provider.CopyFile(Path, path, true);
        return new FilePath(path, _provider);
    }

    /// <summary>Copies the file to a folder, overwriting any file with the same name.</summary>
    /// <param name="folder">The destination folder, bound to the same provider instance as this file.</param>
    /// <returns>A new FilePath instance representing the copied file.</returns>
    /// <exception cref="ArgumentException">The folder uses a different file-system provider instance.</exception>
    public FilePath CopyTo(FolderPath folder)
    {
        ValidateDestinationProvider(folder);
        LogFileOperationWithDestination("Copying File: {Source} > {Destination}", this, folder);

        folder.Create();
        return CopyTo(_provider.Combine(folder.Path, Name));
    }

    /// <summary>
    /// Asynchronously copies the file to the destination path, overwriting any existing file.
    /// </summary>
    /// <param name="path">The destination path. Relative paths use the process's current directory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A new FilePath instance representing the copied file.</returns>
#pragma warning disable RS0026 // The v4 type rename intentionally preserves path- and folder-specific overloads.
    public async Task<FilePath> CopyToAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogFileOperationWithDestination("Copying File: {Source} > {Destination}", this, path);

        var sourceStream = _provider.OpenRead(Path);
        await using (sourceStream.ConfigureAwait(false))
        {
            var destStream = _provider.Create(path);
            await using (destStream.ConfigureAwait(false))
            {
                await sourceStream.CopyToAsync(destStream, cancellationToken).ConfigureAwait(false);
                if (FileCopyMetadata.UsesUnixPermissions(_provider))
                {
                    await destStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    FileCopyMetadata.CopyUnixPermissions(_provider, sourceStream, destStream);
                }
            }
        }

        return new FilePath(path, _provider);
    }

    /// <summary>
    /// Asynchronously copies the file to a folder, overwriting any file with the same name.
    /// </summary>
    /// <param name="folder">The destination folder, bound to the same provider instance as this file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A new FilePath instance representing the copied file.</returns>
    /// <exception cref="ArgumentException">The folder uses a different file-system provider instance.</exception>
    public async Task<FilePath> CopyToAsync(FolderPath folder, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDestinationProvider(folder);
        LogFileOperationWithDestination("Copying File: {Source} > {Destination}", this, folder);

        await folder.CreateAsync(cancellationToken).ConfigureAwait(false);
        return await CopyToAsync(_provider.Combine(folder.Path, Name), cancellationToken).ConfigureAwait(false);
    }
#pragma warning restore RS0026

    /// <summary>Returns a random path in the temporary directory without creating or reserving a file.</summary>
    /// <remarks>
    /// Prefer <see cref="TempFile"/> with <c>using</c> or <c>await using</c> for automatic cleanup.
    /// A <see cref="TempFile"/> also starts with an uncreated path; create or write its file when needed.
    /// </remarks>
    public static FilePath GetNewTemporaryFilePath()
    {
        var provider = AmbientModuleOutputContext.CurrentFileSystemProvider;
        var path = provider.Combine(provider.GetTempPath(), provider.GetRandomFileName());

        LogFileOperation("Temporary File Path: {Path}", path);

        return new FilePath(path, provider);
    }

    /// <summary>
    /// Converts a string to a file path relative to the process's current directory.
    /// </summary>
    /// <param name="path">The path to convert. Absolute paths retain their location.</param>
    /// <returns>The file path, or null for a null or empty string.</returns>
    public static implicit operator FilePath?(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        return new FileInfo(path);
    }

    [return: NotNullIfNotNull("fileInfo")]
    public static implicit operator FilePath?(FileInfo? fileInfo)
    {
        if (fileInfo == null)
        {
            return null;
        }

        return new FilePath(fileInfo);
    }

    [return: NotNullIfNotNull(parameterName: "file")]
    public static implicit operator string?(FilePath? file)
    {
        return file?.Path;
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return Path;
    }

    /// <inheritdoc/>
    public bool Equals(FilePath? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (!ReferenceEquals(_provider, other._provider))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);
        }

        return Path == other.Path;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj))
        {
            return true;
        }

        return obj is FilePath other && Equals(other);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        if (OperatingSystem.IsWindows())
        {
            return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Path), RuntimeHelpers.GetHashCode(_provider));
        }

        return HashCode.Combine(Path.GetHashCode(), RuntimeHelpers.GetHashCode(_provider));
    }

    public static bool operator ==(FilePath? left, FilePath? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(FilePath? left, FilePath? right)
    {
        return !Equals(left, right);
    }

    private void ValidateDestinationProvider(FolderPath folder)
    {
        if (!ReferenceEquals(_provider, folder.Provider))
        {
            throw new ArgumentException("The destination folder must use the same file-system provider instance as this file.", nameof(folder));
        }
    }

    /// <summary>
    /// Logs a file operation.
    /// </summary>
    private static void LogFileOperation(string messageTemplate, object? arg1)
    {
        ModuleLogger.Current.LogDebug(messageTemplate, arg1);
    }

    /// <summary>
    /// Logs a file operation for operations with source and destination.
    /// </summary>
    private static void LogFileOperationWithDestination(string messageTemplate, object? source, object? destination)
    {
        ModuleLogger.Current.LogDebug(messageTemplate, source, destination);
    }
}
