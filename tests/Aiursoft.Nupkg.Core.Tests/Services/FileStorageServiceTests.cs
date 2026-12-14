using System.Text;
using Aiursoft.Nupkg.Core.Configuration;
using Aiursoft.Nupkg.Core.Storage;
using Microsoft.Extensions.Options;
using Xunit;
using Assert = Xunit.Assert;

// ReSharper disable InconsistentNaming

namespace Aiursoft.Nupkg.Core.Tests.Services
{
    public class FileStorageServiceTests
    {
        public class GetAsync : FactsBase
        {
            [Fact]
            public async Task ThrowsIfStorePathDoesNotExist()
            {
                await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
                    _target.GetAsync("hello.txt", TestContext.Current.CancellationToken));
            }

            [Fact]
            public async Task ThrowsIfFileDoesNotExist()
            {
                // Ensure the store path exists.
                Directory.CreateDirectory(StorePath);

                await Assert.ThrowsAsync<FileNotFoundException>(() =>
                    _target.GetAsync("hello.txt", TestContext.Current.CancellationToken));

                await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
                    _target.GetAsync("hello/world.txt", TestContext.Current.CancellationToken));
            }

            [Fact]
            public async Task GetsStream()
            {
                // Arrange
                await using (var content = StringStream("Hello world"))
                {
                    await _target.PutAsync("hello.txt", content, "text/plain", TestContext.Current.CancellationToken);
                }

                // Act
                var result = await _target.GetAsync("hello.txt", TestContext.Current.CancellationToken);

                // Assert
                Assert.Equal("Hello world", await ToStringAsync(result));
            }

            [Fact]
            public async Task NoAccessOutsideStorePath()
            {
                foreach (var path in OutsideStorePathData)
                {
                    await Assert.ThrowsAsync<ArgumentException>(() =>
                        _target.GetAsync(path, TestContext.Current.CancellationToken));
                }
            }
        }

        public class GetDownloadUriAsync : FactsBase
        {
            [Fact]
            public async Task CreatesUriEvenIfDoesntExist()
            {
                var result = await _target.GetDownloadUriAsync("test.txt", TestContext.Current.CancellationToken);
                var expected = new Uri(Path.Combine(StorePath, "test.txt"));

                Assert.Equal(expected, result);
            }

            [Fact]
            public async Task NoAccessOutsideStorePath()
            {
                foreach (var path in OutsideStorePathData)
                {
                    await Assert.ThrowsAsync<ArgumentException>(() =>
                        _target.GetDownloadUriAsync(path, TestContext.Current.CancellationToken));
                }
            }
        }

        public class PutAsync : FactsBase
        {
            [Fact]
            public async Task SavesContent()
            {
                StoragePutResult result;
                await using (var content = StringStream("Hello world"))
                {
                    result = await _target.PutAsync("test.txt", content, "text/plain", TestContext.Current.CancellationToken);
                }

                var path = Path.Combine(StorePath, "test.txt");

                Assert.True(File.Exists(path));
                Assert.Equal(StoragePutResult.Success, result);
                Assert.Equal("Hello world", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            }

            [Fact]
            public async Task ReturnsAlreadyExistsIfContentAlreadyExists()
            {
                // Arrange
                var path = Path.Combine(StorePath, "test.txt");

                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new ArgumentNullException(nameof(path)));
                await File.WriteAllTextAsync(path, "Hello world", TestContext.Current.CancellationToken);

                StoragePutResult result;
                await using (var content = StringStream("Hello world"))
                {
                    // Act
                    result = await _target.PutAsync("test.txt", content, "text/plain", TestContext.Current.CancellationToken);
                }

                // Assert
                Assert.Equal(StoragePutResult.AlreadyExists, result);
            }

            [Fact]
            public async Task ReturnsConflictIfContentAlreadyExistsButContentsDoNotMatch()
            {
                // Arrange
                var path = Path.Combine(StorePath, "test.txt");

                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new ArgumentNullException(nameof(path)));
                await File.WriteAllTextAsync(path, "Hello world", TestContext.Current.CancellationToken);

                StoragePutResult result;
                await using (var content = StringStream("foo bar"))
                {
                    // Act
                    result = await _target.PutAsync("test.txt", content, "text/plain", TestContext.Current.CancellationToken);
                }

                // Assert
                Assert.Equal(StoragePutResult.Conflict, result);
            }

            [Fact]
            public async Task ConcurrentIdenticalWritesSucceedWithoutSharingViolationOrTempFiles()
            {
                var payload = Encoding.ASCII.GetBytes(new string('X', 512 * 1024));
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var tasks = Enumerable.Range(0, 16)
                    .Select(_ => Task.Run(async () =>
                    {
                        await gate.Task;
                        await using var content = new MemoryStream(payload, writable: false);
                        return await _target.PutAsync(
                            "concurrent/pkg.nupkg",
                            content,
                            "binary/octet-stream",
                            TestContext.Current.CancellationToken);
                    }, TestContext.Current.CancellationToken))
                    .ToArray();

                gate.SetResult();
                var results = await Task.WhenAll(tasks);

                Assert.Equal(1, results.Count(r => r == StoragePutResult.Success));
                Assert.Equal(15, results.Count(r => r == StoragePutResult.AlreadyExists));

                var storedPath = Path.Combine(StorePath, "concurrent", "pkg.nupkg");
                Assert.Equal(payload, await File.ReadAllBytesAsync(storedPath, TestContext.Current.CancellationToken));
                Assert.Empty(Directory.GetFiles(Path.Combine(StorePath, "concurrent"), "*.tmp"));
            }

            [Fact]
            public async Task ConcurrentConflictingWritesPreserveWinnerAndReportConflict()
            {
                var payloadA = Encoding.ASCII.GetBytes(new string('A', 256 * 1024));
                var payloadB = Encoding.ASCII.GetBytes(new string('B', 256 * 1024));
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var taskA = Task.Run(async () =>
                {
                    await gate.Task;
                    await using var content = new MemoryStream(payloadA, writable: false);
                    return await _target.PutAsync(
                        "conflict/pkg.nupkg",
                        content,
                        "binary/octet-stream",
                        TestContext.Current.CancellationToken);
                }, TestContext.Current.CancellationToken);

                var taskB = Task.Run(async () =>
                {
                    await gate.Task;
                    await using var content = new MemoryStream(payloadB, writable: false);
                    return await _target.PutAsync(
                        "conflict/pkg.nupkg",
                        content,
                        "binary/octet-stream",
                        TestContext.Current.CancellationToken);
                }, TestContext.Current.CancellationToken);

                gate.SetResult();
                var results = await Task.WhenAll(taskA, taskB);

                Assert.Equal(1, results.Count(r => r == StoragePutResult.Success));
                Assert.Equal(1, results.Count(r => r == StoragePutResult.Conflict));

                var storedBytes = await File.ReadAllBytesAsync(
                    Path.Combine(StorePath, "conflict", "pkg.nupkg"),
                    TestContext.Current.CancellationToken);
                Assert.True(storedBytes.SequenceEqual(payloadA) || storedBytes.SequenceEqual(payloadB));
                Assert.Empty(Directory.GetFiles(Path.Combine(StorePath, "conflict"), "*.tmp"));
            }

            [Fact]
            public async Task CancelledWriteDoesNotLeavePartialDestinationOrTempFile()
            {
                using var cts = new CancellationTokenSource();
                await using var stream = new CancellingStream(cts);

                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    _target.PutAsync("cancelled/pkg.nupkg", stream, "binary/octet-stream", cts.Token));

                var directory = Path.Combine(StorePath, "cancelled");
                Assert.False(File.Exists(Path.Combine(directory, "pkg.nupkg")));
                Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            }

            [Fact]
            public async Task NoAccessOutsideStorePath()
            {
                foreach (var path in OutsideStorePathData)
                {
                    await using var content = StringStream("Hello world");
                    await Assert.ThrowsAsync<ArgumentException>(() =>
                        _target.PutAsync(path, content, "text/plain", TestContext.Current.CancellationToken));
                }
            }
        }

        public class DeleteAsync : FactsBase
        {
            [Fact]
            public async Task DoesNotThrowIfPathDoesNotExist()
            {
                await _target.DeleteAsync("test.txt", TestContext.Current.CancellationToken);
            }

            [Fact]
            public async Task Deletes()
            {
                // Arrange
                var path = Path.Combine(StorePath, "test.txt");

                Directory.CreateDirectory(StorePath);
                await File.WriteAllTextAsync(path, "Hello world", TestContext.Current.CancellationToken);

                // Act & Assert
                await _target.DeleteAsync("test.txt", TestContext.Current.CancellationToken);

                Assert.False(File.Exists(path));
            }

            [Fact]
            public async Task NoAccessOutsideStorePath()
            {
                foreach (var path in OutsideStorePathData)
                {
                    await Assert.ThrowsAsync<ArgumentException>(() =>
                        _target.DeleteAsync(path, TestContext.Current.CancellationToken));
                }
            }
        }

        public class FactsBase : IDisposable
        {
            protected readonly string StorePath;
            protected readonly FileStorageService _target;

            protected FactsBase()
            {
                StorePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
                var options = new FixedStorageOptions(new FileSystemStorageOptions { Path = StorePath });
                _target = new FileStorageService(options);

            }

            public void Dispose()
            {
                try
                {
                    Directory.Delete(StorePath, recursive: true);
                }
                catch (DirectoryNotFoundException)
                {
                }
            }

            protected Stream StringStream(string input)
            {
                var bytes = Encoding.ASCII.GetBytes(input);

                return new MemoryStream(bytes);
            }

            protected async Task<string> ToStringAsync(Stream input)
            {
                using var reader = new StreamReader(input);
                return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
            }

            protected IEnumerable<string> OutsideStorePathData
            {
                get
                {
                    var fullPath = Path.GetFullPath(StorePath);
                    yield return "../file";
                    yield return ".";
                    yield return $"../{Path.GetFileName(StorePath)}";
                    yield return $"../{Path.GetFileName(StorePath)}suffix";
                    yield return $"../{Path.GetFileName(StorePath)}suffix/file";
                    yield return fullPath;
                    yield return fullPath + Path.DirectorySeparatorChar;
                    yield return fullPath + Path.DirectorySeparatorChar + "..";
                    yield return fullPath + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "file";
                    yield return Path.GetPathRoot(StorePath);
                    yield return Path.Combine(Path.GetPathRoot(StorePath) ?? throw new ArgumentNullException(nameof(StorePath)), "file");
                }
            }
        }
    }
    internal sealed class FixedStorageOptions(FileSystemStorageOptions value) : IOptionsSnapshot<FileSystemStorageOptions>
    {
        public FileSystemStorageOptions Value => value;
        public FileSystemStorageOptions Get(string name) => value;
    }

    internal sealed class CancellingStream(CancellationTokenSource cts) : Stream
    {
        private bool _firstRead = true;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_firstRead)
            {
                _firstRead = false;
                "partial-data"u8.CopyTo(buffer.Span);
                return ValueTask.FromResult(12);
            }

            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }
    }
}
