using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Services;

public sealed class DependencyAnalyzer(
    IDependencyVersionsFetcher dependencyVersionsFetcher,
    FutureVersionResolver futureVersionResolver,
    TargetFrameworksResolver targetFrameworksResolver,
    DependencyTreeResolver dependencyTreeResolver,
    IgnoreResolverFactory ignoreResolverFactory,
    DependencyUpdateProcessor dependencyUpdateProcessor,
    ILogger<DependencyAnalyzer> logger
)
{
    public async Task<DependencyAnalysisResult> AnalyzeDependenciesAsync(
        NugetUpdaterContext nugetUpdaterContext,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var ignoreResolver = ignoreResolverFactory.Create(ignoreEntries);

        nugetUpdaterContext = await dependencyTreeResolver.ResolveTargetFrameworksAsync(
            nugetUpdaterContext,
            sourceRepositories,
            cachingConfiguration,
            cancellationToken
        );

        // Resolve possible package versions
        var possiblePackageVersionsResult = await ResolvePossiblePackageVersionsAsync(
            nugetUpdaterContext,
            sourceRepositories,
            ignoreResolver,
            cachingConfiguration,
            cancellationToken
        );

        // Process dependencies to update
        var processingResult = dependencyUpdateProcessor.ProcessDependenciesToUpdate(
            ignoreResolver,
            possiblePackageVersionsResult.CurrentPackageVersions,
            possiblePackageVersionsResult.DependencyToUpdate
        );

        var packageFlags = processingResult.PackageFlags;
        var dependenciesToCheck = processingResult.DependenciesToCheck;
        var packageDependencies = new Dictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>>();

        // Process dependencies to check
        await ProcessDependenciesToCheckAsync(
            ignoreResolver,
            possiblePackageVersionsResult.CurrentPackageVersions,
            packageFlags,
            dependenciesToCheck,
            sourceRepositories,
            nugetUpdaterContext,
            packageDependencies,
            cachingConfiguration,
            cancellationToken
        );

        ResolveUnknownFlags(packageDependencies, packageFlags);

        foreach (var (package, dependencies) in possiblePackageVersionsResult.CurrentDependencies)
        {
            packageDependencies.TryAdd(package, dependencies);
        }

        return new DependencyAnalysisResult(
            possiblePackageVersionsResult.DependencyToUpdate,
            packageFlags,
            packageDependencies
        );
    }

    private async Task<ResolvePossiblePackageVersionsResult> ResolvePossiblePackageVersionsAsync(
        NugetUpdaterContext nugetUpdaterContext,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        IgnoreResolver ignoreResolver,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var dependencies = nugetUpdaterContext.MapSourceToDependency(logger);
        var results = new ConcurrentBag<KeyValuePair<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>>>();
        var currentDependencies = new ConcurrentDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>>();

        // Limit parallelism to avoid overwhelming system resources
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
            CancellationToken = cancellationToken,
        };

        // Process dependencies in parallel
        await ProcessCollectionHelper.ForEachAsync(dependencies, parallelOptions, async (dependencyPair, token) =>
        {
            var (dependency, sources) = dependencyPair;
            var dependencyName = dependency.NugetPackage.GetPackageName();
            var dependencyVersion = dependency.NugetPackage.GetVersion();

            try
            {
                var versions = await dependencyVersionsFetcher.FetchDependencyVersionsAsync(
                    dependency,
                    sources,
                    sourceRepositories,
                    cachingConfiguration,
                    token
                );

                var futureVersions = futureVersionResolver.ResolveFutureVersion(
                        dependencyName,
                        dependencyVersion,
                        versions,
                        ignoreResolver
                    )
                    .AsValueEnumerable()
                    .Select(x => new PossiblePackageVersion(
                        x,
                        targetFrameworksResolver.GetPreferredDependencySets(x.DependencySets, dependency.TargetFrameworks)
                    ))
                    .Where(x => x.CompatibleDependencySets.Count > 0)
                    .ToList();

                var currentVersion = versions.AsValueEnumerable().SingleOrDefault(x => dependencyVersion is not null && dependencyVersion == x);

                if (currentVersion is not null)
                {
                    foreach (var targetFramework in dependency.TargetFrameworks)
                    {
                        foreach (var dependencySet in targetFrameworksResolver.GetPreferredDependencySets(currentVersion.DependencySets, [targetFramework]))
                        {
                            currentDependencies.TryAdd((new Package(dependencyName, dependencyVersion!), targetFramework), dependencySet.Packages);
                        }
                    }
                }

                if (futureVersions.Count == 0)
                {
                    if (logger.IsEnabled(LogLevel.Debug))
                    {
                        logger.LogDebug("The dependency {DependencyName} with version {Version} is up to date", dependencyName, dependencyVersion);
                    }

                    return;
                }

                results.Add(KeyValuePair.Create<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>>(
                    new UpdateCandidate(
                        dependency,
                        currentVersion
                    ),
                    futureVersions
                ));
            }
            catch (Exception ex)
            {
                if (logger.IsEnabled(LogLevel.Error))
                {
                    logger.LogError(ex, "Error processing dependency {DependencyName} with version {Version}", dependencyName, dependencyVersion);
                }
            }
        });

        return new ResolvePossiblePackageVersionsResult(
            results.AsValueEnumerable()
                .OrderBy(r => r.Key.NugetDependency.NugetPackage.GetPackageName())
                .ToDictionary(),
            GetCurrentPackageVersions(nugetUpdaterContext.Dependencies),
            currentDependencies
        );
    }

    /// <summary>
    /// Maps each package to the version declared for each target framework.
    /// When declarations disagree, the lowest version wins, because it is the hardest one to satisfy.
    /// </summary>
    private static IReadOnlyDictionary<string, IDictionary<string, PackageVersion>> GetCurrentPackageVersions(
        IReadOnlyCollection<NugetDependency> dependencies
    )
    {
        var currentPackageVersions = new Dictionary<string, IDictionary<string, PackageVersion>>(StringComparer.OrdinalIgnoreCase);

        foreach (var dependency in dependencies)
        {
            if (dependency.NugetPackage.GetVersion() is not { } version)
            {
                continue;
            }

            var packageName = dependency.NugetPackage.GetPackageName();
            if (!currentPackageVersions.TryGetValue(packageName, out var frameworkVersions))
            {
                frameworkVersions = new Dictionary<string, PackageVersion>();
                currentPackageVersions[packageName] = frameworkVersions;
            }

            foreach (var targetFramework in dependency.TargetFrameworks.AsValueEnumerable().Select(x => x.TargetFramework))
            {
                if (!frameworkVersions.TryGetValue(targetFramework, out var knownVersion) || version < knownVersion)
                {
                    frameworkVersions[targetFramework] = version;
                }
            }
        }

        return currentPackageVersions;
    }

    private async Task ProcessDependenciesToCheckAsync(
        IgnoreResolver ignoreResolver,
        IReadOnlyDictionary<string, IDictionary<string, PackageVersion>> currentPackageVersionsPerTargetFramework,
        IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> packageFlags,
        Queue<(Package Package, IReadOnlyCollection<NugetTargetFramework> NugetTargetFrameworks)> dependenciesToCheck,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        NugetUpdaterContext context,
        IDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>> packageDependencies,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        // The same package is checked once per target framework
        var packagesMetadata = new Dictionary<Package, PackageVersionWithDependencySets?>();

        while (dependenciesToCheck.TryDequeue(out var item))
        {
            var (package, targetFrameworks) = item;

            if (!packagesMetadata.TryGetValue(package, out var packageMetadata))
            {
                packageMetadata = await dependencyVersionsFetcher.FetchPackageMetadataAsync(
                    package,
                    [.. context.GetSourcesForPackage(package.Name, logger)],
                    sourceRepositories,
                    cachingConfiguration,
                    cancellationToken
                );
                packagesMetadata.Add(package, packageMetadata);
            }

            if (packageMetadata is not null)
            {
                ProcessPackageMetadata(
                    ignoreResolver,
                    currentPackageVersionsPerTargetFramework,
                    package,
                    targetFrameworks,
                    packageMetadata,
                    packageFlags,
                    dependenciesToCheck,
                    packageDependencies
                );
            }
        }
    }

    private void ProcessPackageMetadata(
        IgnoreResolver ignoreResolver,
        IReadOnlyDictionary<string, IDictionary<string, PackageVersion>> currentPackageVersionsPerTargetFramework,
        Package package,
        IReadOnlyCollection<NugetTargetFramework> targetFrameworks,
        PackageVersionWithDependencySets packageVersion,
        IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> packageFlags,
        Queue<(Package Package, IReadOnlyCollection<NugetTargetFramework> NugetTargetFrameworks)> dependenciesToCheck,
        IDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>> packageDependencies
    )
    {
        foreach (var dependencySet in targetFrameworksResolver.GetPreferredDependencySets(packageVersion.DependencySets, targetFrameworks))
        {
            packageDependencies[(package, new NugetTargetFramework(dependencySet.TargetFramework))] = dependencySet.Packages;
            dependencyUpdateProcessor.ProcessDependencySet(
                ignoreResolver,
                currentPackageVersionsPerTargetFramework,
                packageFlags,
                dependenciesToCheck,
                dependencySet
            );
        }
    }

    /// <summary>
    /// Marks every package that reaches an ignored dependency in the same target framework, and all remaining packages as valid.
    /// </summary>
    private static void ResolveUnknownFlags(
        IReadOnlyDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>> packageDependencies,
        IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> packageFlags
    )
    {
        var dependentPackages = packageDependencies
            .SelectMany(x => x.Value
                .Where(dependency => dependency.MinVersion is not null)
                .Select(dependency => (Dependency: (new Package(dependency.Id, dependency.MinVersion!), x.Key.TargetFramework), Dependent: x.Key.Package))
            )
            .ToLookup(x => x.Dependency, x => x.Dependent);

        var ignoredPackages = new Queue<(Package Package, NugetTargetFramework TargetFramework)>(
            packageFlags.AsValueEnumerable()
                .SelectMany(x => x.Value.AsValueEnumerable()
                    .Where(f => f.Value is EDependencyFlag.ContainsIgnoredDependency)
                    .Select(f => (x.Key, f.Key))
                    .ToList()
                )
                .ToList()
        );

        while (ignoredPackages.TryDequeue(out var ignoredPackage))
        {
            foreach (var dependent in dependentPackages[ignoredPackage])
            {
                var frameworkFlags = packageFlags[dependent];
                if (frameworkFlags[ignoredPackage.TargetFramework] is EDependencyFlag.Unknown)
                {
                    frameworkFlags[ignoredPackage.TargetFramework] = EDependencyFlag.ContainsIgnoredDependency;
                    ignoredPackages.Enqueue((dependent, ignoredPackage.TargetFramework));
                }
            }
        }

        foreach (var frameworkFlags in packageFlags.Values)
        {
            foreach (var (targetFramework, flag) in frameworkFlags)
            {
                if (flag is EDependencyFlag.Unknown)
                {
                    frameworkFlags[targetFramework] = EDependencyFlag.Valid;
                }
            }
        }
    }
}
