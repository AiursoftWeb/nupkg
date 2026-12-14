using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Aiursoft.Nupkg.Core;
using Aiursoft.Nupkg.Core.Authentication;
using Aiursoft.Nupkg.Core.Configuration;
using Aiursoft.Nupkg.Core.Extensions;
using Aiursoft.Nupkg.Core.Indexing;
using Aiursoft.Nupkg.Core.Search;
using Aiursoft.Nupkg.Core.Storage;
using Aiursoft.Nupkg.Core.Upstream;
using Aiursoft.Nupkg.Entities;
using Aiursoft.Nupkg.Protocol;
using Aiursoft.Nupkg.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NuGet.Versioning;

namespace Aiursoft.Nupkg.Tests.IntegrationTests;

[TestClass]
public class MirrorCompatibilityTests
{
    [TestMethod]
    [DataRow("gzip")]
    [DataRow("deflate")]
    public async Task MirrorReadsCompressedUpstreamMetadataAlongsideTemplateHttpClients(string encoding)
    {
        using var reservation = new TestPortReservation();
        var origin = $"http://127.0.0.1:{reservation.Port}";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{reservation.Port}");
        await using var upstream = builder.Build();
        reservation.ConfigureServer(upstream);
        var resources = new[]
        {
            ("PackageBaseAddress/3.0.0", "/flat/"),
            ("RegistrationsBaseUrl/3.6.0", "/registration/"),
            ("SearchQueryService/3.4.0", "/search")
        }.Select(r => new Dictionary<string, string> { ["@type"] = r.Item1, ["@id"] = origin + r.Item2 });
        var serviceIndex = JsonSerializer.Serialize(new { version = "3.0.0", resources });
        const string registration = """
            {"count":1,"items":[{"count":1,"lower":"1.2.3","upper":"1.2.3","items":[
              {"catalogEntry":{"id":"Compression.Package","version":"1.2.3","listed":true}}
            ]}]}
            """;
        upstream.Run(async context =>
        {
            context.Response.ContentType = "application/json";
            context.Response.Headers.ContentEncoding = encoding;
            await using Stream compressed = encoding == "gzip"
                ? new GZipStream(context.Response.Body, CompressionMode.Compress, leaveOpen: true)
                : new DeflateStream(context.Response.Body, CompressionMode.Compress, leaveOpen: true);
            var json = context.Request.Path == "/v3/index.json" ? serviceIndex : registration;
            await compressed.WriteAsync(Encoding.UTF8.GetBytes(json));
        });
        await upstream.StartAsync();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHttpClient();
            services.Configure<MirrorOptions>(options =>
            {
                options.Enabled = true;
                options.PackageSource = new Uri(origin + "/v3/index.json");
            });
            services.AddNupkgServices();
            await using var provider = services.BuildServiceProvider();
            var client = provider.GetRequiredService<NuGetClient>();
            var packages = await client.GetPackageMetadataAsync("Compression.Package");
            Assert.HasCount(1, packages);
            Assert.AreEqual("Compression.Package", packages[0].PackageId);
            Assert.AreEqual("1.2.3", packages[0].Version);
        }
        finally
        {
            await upstream.StopAsync();
        }
    }

    [TestMethod]
    public async Task SqliteSupportedDbEnablesWalAndBusyTimeoutPragmas()
    {
        var dbPath = NewTempDbPath();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            new SqliteSupportedDb(allowCache: false, splitQuery: true)
                .RegisterFunction(services, $"DataSource={dbPath};Pooling=False");

            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<SqliteContext>();
            await context.Database.MigrateAsync();

            await context.Database.OpenConnectionAsync();
            var connection = context.Database.GetDbConnection();
            Assert.AreEqual("wal", await ExecutePragmaStringAsync(connection, "PRAGMA journal_mode;"));
            Assert.AreEqual(5000L, await ExecutePragmaLongAsync(connection, "PRAGMA busy_timeout;"));
            Assert.AreEqual(1L, await ExecutePragmaLongAsync(connection, "PRAGMA synchronous;"));
        }
        finally
        {
            DeleteSqliteFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task PackageDatabaseAddAsyncDistinguishesDuplicateFromConstraintFailure()
    {
        var dbPath = NewTempDbPath();
        try
        {
            await using var context = CreateSqliteContext(dbPath);
            await context.Database.MigrateAsync();
            var db = new PackageDatabase(context);

            Assert.AreEqual(
                PackageAddResult.Success,
                await db.AddAsync(MakePackage("Test.Package", "1.0.0"), CancellationToken.None));

            Assert.AreEqual(
                PackageAddResult.PackageAlreadyExists,
                await db.AddAsync(MakePackage("Test.Package", "1.0.0"), CancellationToken.None));

            // NOT NULL constraint violation on NormalizedVersionString must surface as
            // DbUpdateException rather than being masked as PackageAlreadyExists.
            var broken = MakePackage("Test.Package", "2.0.0");
            broken.NormalizedVersionString = null!;

            await Assert.ThrowsAsync<DbUpdateException>(() =>
                db.AddAsync(broken, CancellationToken.None));

            Assert.IsFalse(await db.ExistsAsync("Test.Package", NuGetVersion.Parse("2.0.0"), CancellationToken.None));
        }
        finally
        {
            DeleteSqliteFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task PackageServiceMirrorHandlesConcurrentWinnerAndLocalAuthorityBlock()
    {
        var dbPath = NewTempDbPath();
        try
        {
            await using var context = CreateSqliteContext(dbPath);
            await context.Database.MigrateAsync();
            var db = new PackageDatabase(context);

            // Case 1: concurrent winner committed the row and this request observes PackageAlreadyExists.
            var winnerService = new PackageService(
                db,
                new SingleStreamUpstream(),
                new ConcurrentWinnerIndexer(db, commitWinnerRow: true),
                NullLogger<PackageService>.Instance);

            Assert.IsTrue(await winnerService.ExistsAsync(
                "Concurrent.Package",
                NuGetVersion.Parse("1.0.0"),
                CancellationToken.None));

            var found = await winnerService.FindPackageOrNullAsync(
                "Concurrent.Package",
                NuGetVersion.Parse("1.0.0"),
                CancellationToken.None);
            Assert.IsNotNull(found);

            // Case 2: indexer returns PackageAlreadyExists without inserting the version
            // (e.g. concurrent local publication claimed the family) -> must still return false/null.
            var blockedService = new PackageService(
                db,
                new SingleStreamUpstream(),
                new ConcurrentWinnerIndexer(db, commitWinnerRow: false),
                NullLogger<PackageService>.Instance);

            Assert.IsFalse(await blockedService.ExistsAsync(
                "Blocked.Package",
                NuGetVersion.Parse("1.0.0"),
                CancellationToken.None));

            Assert.IsNull(await blockedService.FindPackageOrNullAsync(
                "Blocked.Package",
                NuGetVersion.Parse("1.0.0"),
                CancellationToken.None));
        }
        finally
        {
            DeleteSqliteFiles(dbPath);
        }
    }

    [TestMethod]
    public async Task ParallelColdMirrorOnSqliteSucceedsWithoutLockupOrSpurious404()
    {
        var dbPath = NewTempDbPath();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"nupkg-store-{Guid.NewGuid():N}");
        try
        {
            var archives = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Parallel.Shared"] = BuildTestNupkg("Parallel.Shared", "1.0.0", 256 * 1024)
            };
            for (var i = 0; i < 8; i++)
            {
                var id = $"Parallel.Distinct{i}";
                archives[id] = BuildTestNupkg(id, "1.0.0", 64 * 1024);
            }

            var services = new ServiceCollection();
            services.AddLogging();
            new SqliteSupportedDb(allowCache: false, splitQuery: true)
                .RegisterFunction(services, $"DataSource={dbPath};Pooling=False");
            services.AddScoped<NupkgDbContext>(sp => sp.GetRequiredService<SqliteContext>());
            services.Configure<NupkgOptions>(_ => { });
            services.Configure<MirrorOptions>(o =>
            {
                o.Enabled = true;
                o.PackageSource = new Uri("https://api.nuget.org/v3/index.json");
            });
            services.Configure<FileSystemStorageOptions>(o => o.Path = storageRoot);
            services.AddSingleton<SystemTime>();
            services.AddScoped<IStorageService, FileStorageService>();
            services.AddScoped<IPackageStorageService, PackageStorageService>();
            services.AddScoped<ISearchIndexer, NullSearchIndexer>();
            services.AddScoped<PackageDatabase>();
            services.AddScoped<IPackageIndexingService, PackageIndexingService>();
            services.AddSingleton<IUpstreamClient>(new InMemoryArchiveUpstream(archives));
            services.AddScoped<PackageService>();

            await using var provider = services.BuildServiceProvider();
            await using (var initScope = provider.CreateAsyncScope())
            {
                await initScope.ServiceProvider.GetRequiredService<SqliteContext>().Database.MigrateAsync();
            }

            // 8-way concurrent same-package cold mirror + 8 distinct packages in parallel.
            var requestedIds = Enumerable.Repeat("Parallel.Shared", 8)
                .Concat(Enumerable.Range(0, 8).Select(i => $"Parallel.Distinct{i}"))
                .ToArray();

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = requestedIds.Select(id => FetchPackageAsync(provider, id, gate.Task)).ToArray();

            gate.SetResult();
            var results = await Task.WhenAll(tasks);

            Assert.IsTrue(results.All(p => p != null), "Every parallel cold mirror request must succeed without 404.");

            // Verify every package file is complete and readable, with no temp files left behind.
            await using var verifyScope = provider.CreateAsyncScope();
            var packageStorage = verifyScope.ServiceProvider.GetRequiredService<IPackageStorageService>();
            foreach (var (id, expectedBytes) in archives)
            {
                await using var stream = await packageStorage.GetPackageStreamAsync(id, NuGetVersion.Parse("1.0.0"), CancellationToken.None);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                CollectionAssert.AreEqual(expectedBytes, copy.ToArray());
            }

            Assert.IsEmpty(Directory.GetFiles(storageRoot, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            DeleteSqliteFiles(dbPath);
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    private static Task<Package?> FetchPackageAsync(IServiceProvider provider, string id, Task gate) =>
        Task.Run(async () =>
        {
            await gate;
            await using var scope = provider.CreateAsyncScope();
            var packageService = scope.ServiceProvider.GetRequiredService<PackageService>();
            return await packageService.FindPackageOrNullAsync(id, NuGetVersion.Parse("1.0.0"), CancellationToken.None);
        });

    private static string NewTempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"nupkg-sqlite-test-{Guid.NewGuid():N}.db");

    private static SqliteContext CreateSqliteContext(string dbPath) => new(
        new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite($"DataSource={dbPath};Pooling=False")
            .Options);

    private static void DeleteSqliteFiles(string dbPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var candidate = dbPath + suffix;
            if (File.Exists(candidate))
            {
                File.Delete(candidate);
            }
        }
    }

    private static async Task<string> ExecutePragmaStringAsync(System.Data.Common.DbConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task<long> ExecutePragmaLongAsync(System.Data.Common.DbConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static Package MakePackage(string id, string version) => new()
    {
        Id = id,
        Version = NuGetVersion.Parse(version),
        Authors = ["Test"],
        Tags = [],
        Description = "test",
        Dependencies = [],
        PackageTypes = [],
        TargetFrameworks = [],
        Listed = true,
        Published = DateTime.UtcNow
    };

    private static byte[] BuildTestNupkg(string id, string version, int payloadBytes)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry($"{id}.nuspec").Open(), Encoding.UTF8))
            {
                writer.Write($"<?xml version=\"1.0\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\"><metadata><id>{id}</id><version>{version}</version><authors>Nupkg Test</authors><description>Concurrent SQLite mirror test fixture.</description></metadata></package>");
            }

            using var contentStream = zip.CreateEntry("lib/net10.0/payload.bin", CompressionLevel.NoCompression).Open();
            var bytes = new byte[payloadBytes];
            Array.Fill(bytes, (byte)'Z');
            contentStream.Write(bytes);
        }

        return buffer.ToArray();
    }

    private sealed class SingleStreamUpstream : IUpstreamClient
    {
        public Task<IReadOnlyList<NuGetVersion>> ListPackageVersionsAsync(string id, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<NuGetVersion>>([]);

        public Task<IReadOnlyList<Package>> ListPackagesAsync(string id, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Package>>([]);

        public Task<Stream> DownloadPackageOrNullAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
    }

    private sealed class ConcurrentWinnerIndexer(PackageDatabase db, bool commitWinnerRow) : IPackageIndexingService
    {
        public Task<PackageIndexingResult> IndexAsync(Stream packageStream, CancellationToken cancellationToken)
            => IndexAsync(packageStream, PackagePublisher.System, cancellationToken);

        public async Task<PackageIndexingResult> IndexAsync(
            Stream packageStream,
            PackagePublisher publisher,
            CancellationToken cancellationToken)
        {
            if (commitWinnerRow)
            {
                await db.AddAsync(MakePackage("Concurrent.Package", "1.0.0"), cancellationToken);
            }

            return PackageIndexingResult.PackageAlreadyExists;
        }
    }

    private sealed class InMemoryArchiveUpstream(IReadOnlyDictionary<string, byte[]> archives) : IUpstreamClient
    {
        public Task<IReadOnlyList<NuGetVersion>> ListPackageVersionsAsync(string id, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<NuGetVersion>>([]);

        public Task<IReadOnlyList<Package>> ListPackagesAsync(string id, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Package>>([]);

        public Task<Stream> DownloadPackageOrNullAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
        {
            return Task.FromResult<Stream>(archives.TryGetValue(id, out var bytes)
                ? new MemoryStream(bytes, writable: false)
                : null!);
        }
    }
}
