using Aiursoft.Nupkg.Entities;
using Aiursoft.Nupkg.Core.Authentication;
using Aiursoft.Nupkg.Core.Configuration;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using Aiursoft.Nupkg.Core.Indexing;
using Aiursoft.Nupkg.Core.Upstream;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;

namespace Aiursoft.Nupkg.Core
{
    public class PackageService : IPackageService
    {
        private readonly IOptions<MirrorOptions> _mirrorOptions;
        private readonly PackageDatabase _db;
        private readonly IUpstreamClient _upstream;
        private readonly IPackageIndexingService _indexer;
        private readonly ILogger<PackageService> _logger;

        public PackageService(
            PackageDatabase db,
            IUpstreamClient upstream,
            IPackageIndexingService indexer,
            ILogger<PackageService> logger, IOptions<MirrorOptions> mirrorOptions = null)
        {
            _mirrorOptions = mirrorOptions;
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _upstream = upstream ?? throw new ArgumentNullException(nameof(upstream));
            _indexer = indexer ?? throw new ArgumentNullException(nameof(indexer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<IReadOnlyList<NuGetVersion>> FindPackageVersionsAsync(
            string id,
            CancellationToken cancellationToken)
        {
            var upstreamVersions = await _db.IsLocallyManagedAsync(id, cancellationToken)
                ? Array.Empty<NuGetVersion>()
                : await _upstream.ListPackageVersionsAsync(id, cancellationToken);

            // Merge the local package versions into the upstream package versions.
            var localPackages = await _db.FindAsync(id, includeUnlisted: true, cancellationToken);
            var localVersions = localPackages.Select(p => p.Version);

            if (!upstreamVersions.Any()) return localVersions.ToList();
            if (!localPackages.Any()) return upstreamVersions;

            return upstreamVersions.Concat(localVersions).Distinct().ToList();
        }

        public async Task<IReadOnlyList<Package>> FindPackagesAsync(string id, CancellationToken cancellationToken)
        {
            var upstreamPackages = await _db.IsLocallyManagedAsync(id, cancellationToken)
                ? Array.Empty<Package>()
                : await _upstream.ListPackagesAsync(id, cancellationToken);
            var localPackages = await _db.FindAsync(id, includeUnlisted: true, cancellationToken);

            if (!upstreamPackages.Any()) return localPackages;
            if (!localPackages.Any()) return upstreamPackages;

            // Merge the local packages into the upstream packages.
            var result = upstreamPackages.ToDictionary(p => p.Version);
            var local = localPackages.ToDictionary(p => p.Version);

            foreach (var localPackage in local)
            {
                result[localPackage.Key] = localPackage.Value;
            }

            return result.Values.ToList();
        }

        public async Task<Package> FindPackageOrNullAsync(
            string id,
            NuGetVersion version,
            CancellationToken cancellationToken)
        {
            if (!await MirrorAsync(id, version, cancellationToken))
            {
                return null;
            }

            return await _db.FindOrNullAsync(id, version, includeUnlisted: true, cancellationToken);
        }

        public async Task<bool> ExistsAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
        {
            return await MirrorAsync(id, version, cancellationToken);
        }

        /// <summary>
        /// Index the package from an upstream if it does not exist locally.
        /// </summary>
        /// <param name="id">The package ID to index from an upstream.</param>
        /// <param name="version">The package version to index from an upstream.</param>
        /// <param name="cancellationToken"></param>
        /// <returns>True if the package exists locally or was indexed from an upstream source.</returns>
        private async Task<bool> MirrorAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
        {
            if (await _db.ExistsAsync(id, version, cancellationToken))
            {
                return true;
            }

            if (await _db.IsLocallyManagedAsync(id, cancellationToken)) return false;

            _logger.LogInformation(
                "Package {PackageId} {PackageVersion} does not exist locally. Checking upstream feed...",
                id,
                version);

            try
            {
                using (var packageStream = await _upstream.DownloadPackageOrNullAsync(id, version, cancellationToken))
                {
                    if (packageStream == null)
                    {
                        _logger.LogWarning(
                            "Upstream feed does not have package {PackageId} {PackageVersion}",
                            id,
                            version);
                        return false;
                    }

                    _logger.LogInformation(
                        "Downloaded package {PackageId} {PackageVersion}, indexing...",
                        id,
                        version);

                    packageStream.Position = 0;
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(packageStream, cancellationToken));
                    packageStream.Position = 0;
                    var publisher = PackagePublisher.System with
                    {
                        MirrorSource = _mirrorOptions?.Value.PackageSource?.AbsoluteUri ?? "unknown",
                        MirrorVersion = version.ToNormalizedString(), MirrorSha256 = hash
                    };
                    var result = await _indexer.IndexAsync(packageStream, publisher, cancellationToken);

                    _logger.LogInformation(
                        "Finished indexing package {PackageId} {PackageVersion} from upstream feed with result {Result}",
                        id,
                        version,
                        result);

                    // PackageAlreadyExists can happen when a concurrent request mirrored this
                    // exact package between our initial check and indexing. Confirm the row is
                    // actually present so concurrent mirror races succeed without masking a
                    // mirror rejected by concurrent local publication of the same package family.
                    return result == PackageIndexingResult.Success ||
                        (result == PackageIndexingResult.PackageAlreadyExists &&
                         await _db.ExistsAsync(id, version, cancellationToken));
                }
            }
            catch (Exception e)
            {
                _logger.LogError(
                    e,
                    "Failed to index package {PackageId} {PackageVersion} from upstream",
                    id,
                    version);

                return false;
            }
        }
    }
}
