using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Aviationexam.DependencyUpdater.Nuget.Services;

/// <summary>
/// Reads the dependencies of every package version that the projects affected by the updates can restore.
/// </summary>
public sealed class PackageCatalogLoader(
    IDependencyVersionsFetcher dependencyVersionsFetcher,
    ILogger<PackageCatalogLoader> logger
)
{
    public async Task LoadAsync(
        PackageCatalog packageCatalog,
        IReadOnlyCollection<NugetUpdateCandidate> candidates,
        NugetUpdaterContext context,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
            CancellationToken = cancellationToken,
        };

        var projectsByTargetFramework = candidates
            .SelectMany(x => context.ProjectGraph.GetProjects(PackageDeclaration.Create(x.NugetDependency)))
            .Distinct()
            .GroupBy(x => x.Context.TargetFramework);

        foreach (var projects in projectsByTargetFramework)
        {
            var targetFramework = new NugetTargetFramework(projects.Key);
            var declaredPackages = projects.SelectMany(context.ProjectGraph.GetRestoredPackages).SelectMany(x => x.PossiblePackages).Distinct().ToList();
            var declaredVersions = declaredPackages
                .Select(x => new Package(x.Name, x.Version))
                .Concat(candidates.Select(x => new Package(x.NugetDependency.NugetPackage.GetPackageName(), new PackageVersion(x.PossiblePackageVersion.PackageVersion))))
                .ToLookup(x => x.Name, StringComparer.OrdinalIgnoreCase);

            var visitedPackages = new HashSet<Package>();
            var packages = declaredPackages.Where(x => x.IsReferenced).SelectMany(x => declaredVersions[x.Name]).Where(visitedPackages.Add).ToList();

            while (packages.Count > 0)
            {
                await ProcessCollectionHelper.ForEachAsync(
                    packages.Where(x => !packageCatalog.TryGet(x, out _)),
                    parallelOptions,
                    async (package, token) => packageCatalog.Add(
                        package.Name,
                        package.Version,
                        await FetchPackageMetadataAsync(package, context, sourceRepositories, cachingConfiguration, token)
                    )
                );

                packages =
                [
                    .. packages
                        .SelectMany(x => packageCatalog.GetDependencies(x, targetFramework, allowNetFrameworkFallback: true) ?? [])
                        .Where(x => x.MinVersion is not null)
                        .SelectMany(x => declaredVersions[x.Id].Append(new Package(x.Id, x.MinVersion!)))
                        .Where(visitedPackages.Add),
                ];
            }
        }
    }

    private async Task<PackageVersionWithDependencySets?> FetchPackageMetadataAsync(
        Package package,
        NugetUpdaterContext context,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var metadata = await dependencyVersionsFetcher.FetchPackageMetadataAsync(
                package,
                [.. context.GetSourcesForPackage(package.Name, logger)],
                sourceRepositories,
                cachingConfiguration,
                cancellationToken
            );

            if (metadata is null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "{PackageName} {Version} was not found in any feed, its dependencies are not checked", package.Name, package.Version.GetSerializedVersion()
                );
            }

            return metadata;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    exception, "Unable to read the dependencies of {PackageName} {Version}, they are not checked", package.Name, package.Version.GetSerializedVersion()
                );
            }

            return null;
        }
    }
}
