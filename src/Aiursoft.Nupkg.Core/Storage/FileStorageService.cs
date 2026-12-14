using Aiursoft.Nupkg.Core.Configuration;
using Aiursoft.Nupkg.Core.Extensions;
using Microsoft.Extensions.Options;

namespace Aiursoft.Nupkg.Core.Storage
{
    /// <summary>
    /// Stores content on disk.
    /// </summary>
    public class FileStorageService : IStorageService
    {
        // See: https://github.com/dotnet/corefx/blob/master/src/Common/src/CoreLib/System/IO/Stream.cs#L35
        private const int DefaultCopyBufferSize = 81920;

        // Striped per-path locks serialize only the microsecond publish check-and-move so
        // File.Move(..., overwrite: false) cannot race on POSIX where rename() overwrites.
        private static readonly Lock[] PathLocks = Enumerable.Range(0, 64).Select(_ => new Lock()).ToArray();

        private readonly string _storePath;

        public FileStorageService(IOptionsSnapshot<FileSystemStorageOptions> options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            // Resolve relative path components ('.'/'..') and ensure there is a trailing slash.
            _storePath = Path.GetFullPath(options.Value.Path);
            if (!_storePath.EndsWith(Path.DirectorySeparatorChar.ToString()))
                _storePath += Path.DirectorySeparatorChar;
        }

        public Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            path = GetFullPath(path);
            var content = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            return Task.FromResult<Stream>(content);
        }

        public Task<Uri> GetDownloadUriAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = new Uri(GetFullPath(path));

            return Task.FromResult(result);
        }

        public async Task<StoragePutResult> PutAsync(
            string path,
            Stream content,
            string contentType,
            CancellationToken cancellationToken = default)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (string.IsNullOrEmpty(contentType)) throw new ArgumentException("Content type is required", nameof(contentType));

            cancellationToken.ThrowIfCancellationRequested();

            path = GetFullPath(path);

            var pathDirectory = Path.GetDirectoryName(path);
            if (pathDirectory == null)
            {
                throw new ArgumentNullException(nameof(pathDirectory));
            }

            // Ensure that the path exists.
            Directory.CreateDirectory(pathDirectory);

            // Write to a unique temporary file in the same directory first, then move into place
            // without overwriting. This guarantees readers and concurrent writers never observe
            // a partially written or exclusively locked file at the destination path.
            var tempPath = Path.Combine(pathDirectory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var fileStream = File.Open(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await content.CopyToAsync(fileStream, DefaultCopyBufferSize, cancellationToken);
                    await fileStream.FlushAsync(cancellationToken);
                }

                var moved = false;
                try
                {
                    lock (GetPathLock(path))
                    {
                        if (!File.Exists(path))
                        {
                            File.Move(tempPath, path, overwrite: false);
                            moved = true;
                        }
                    }

                    if (moved)
                    {
                        return StoragePutResult.Success;
                    }
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Another process created the target path concurrently.
                }

                await using var targetStream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                content.Position = 0;
                return content.Matches(targetStream)
                    ? StoragePutResult.AlreadyExists
                    : StoragePutResult.Conflict;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                File.Delete(GetFullPath(path));
            }
            catch (DirectoryNotFoundException)
            {
            }

            return Task.CompletedTask;
        }

        private string GetFullPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentException("Path is required", nameof(path));
            }

            var fullPath = Path.GetFullPath(Path.Combine(_storePath, path));

            // Verify path is under the _storePath.
            if (!fullPath.StartsWith(_storePath, StringComparison.Ordinal) ||
                fullPath.Length == _storePath.Length)
            {
                throw new ArgumentException("Path resolves outside store path", nameof(path));
            }

            return fullPath;
        }

        private static Lock GetPathLock(string fullPath) =>
            PathLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath) % PathLocks.Length];
    }
}
