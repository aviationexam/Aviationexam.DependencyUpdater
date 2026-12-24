using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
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
        var possiblePackageVersions = await ResolvePossiblePackageVersionsAsync(
            nugetUpdaterContext,
            sourceRepositories,
            ignoreResolver,
            cachingConfiguration,
            cancellationToken
        );

        var metadata = new Dictionary<Package, PackageVersionWithDependencySets?>();
        if (nugetUpdaterContext.ProjectGraph.Nodes.Count > 0)
        {
            var candidateFlags = new Dictionary<UpdateCandidate, IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>>>();
            foreach (var (candidate, versions) in possiblePackageVersions)
            {
                var nodes = nugetUpdaterContext.ProjectGraph.GetNodes(PackageDeclaration.Create(candidate.NugetDependency)).ToList();
                var currentVersions = GetCurrentPackageVersions(nodes);
                candidateFlags.Add(candidate, await ProcessFlagsAsync(
                    ignoreResolver, currentVersions, new Dictionary<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>> { [candidate] = versions },
                    sourceRepositories, nugetUpdaterContext, metadata, cachingConfiguration, cancellationToken
                ));
            }

            return new DependencyAnalysisResult(
                possiblePackageVersions,
                new Dictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>>(),
                metadata
            )
            {
                CandidatePackageFlags = candidateFlags,
            };
        }

        var fallback = GetCurrentPackageVersions(nugetUpdaterContext.Dependencies);
        var packageFlags = await ProcessFlagsAsync(
            ignoreResolver, new PackageBaselines(fallback, fallback), possiblePackageVersions,
            sourceRepositories, nugetUpdaterContext, metadata, cachingConfiguration, cancellationToken
        );
        return new DependencyAnalysisResult(possiblePackageVersions, packageFlags, metadata);
    }

    private async Task<IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>>> ProcessFlagsAsync(
        IgnoreResolver ignoreResolver,
        PackageBaselines currentVersions,
        IReadOnlyDictionary<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>> possiblePackageVersions,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        NugetUpdaterContext nugetUpdaterContext,
        IDictionary<Package, PackageVersionWithDependencySets?> metadata,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var processingResult = dependencyUpdateProcessor.ProcessDependenciesToUpdate(
            ignoreResolver,
            currentVersions,
            possiblePackageVersions
        );

        var packageFlags = processingResult.PackageFlags;
        var dependenciesToCheck = processingResult.DependenciesToCheck;
        var dependentPackages = new Dictionary<(Package Package, NugetTargetFramework TargetFramework), List<Package>>();

        // Process dependencies to check
        await ProcessDependenciesToCheckAsync(
            ignoreResolver,
            currentVersions,
            packageFlags,
            dependenciesToCheck,
            sourceRepositories,
            nugetUpdaterContext,
            dependentPackages,
            metadata,
            cachingConfiguration,
            cancellationToken
        );

        ResolveUnknownFlags(dependentPackages, packageFlags);

        return packageFlags;
    }

    private async Task<IReadOnlyDictionary<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>>> ResolvePossiblePackageVersionsAsync(
        NugetUpdaterContext nugetUpdaterContext,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        IgnoreResolver ignoreResolver,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var dependencies = nugetUpdaterContext.MapSourceToDependency(logger);
        var results = new ConcurrentBag<KeyValuePair<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>>>();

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

        return results.AsValueEnumerable()
                .OrderBy(r => r.Key.NugetDependency.NugetPackage.GetPackageName())
                .ToDictionary();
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
            foreach (var targetFramework in dependency.TargetFrameworks.AsValueEnumerable().Select(x => x.TargetFramework))
            {
                AddVersion(currentPackageVersions, packageName, targetFramework, version);
            }
        }

        return currentPackageVersions;
    }

    private static PackageBaselines GetCurrentPackageVersions(
        IReadOnlyCollection<ProjectNode> nodes
    )
    {
        var versions = new Dictionary<string, IDictionary<string, PackageVersion>>(StringComparer.OrdinalIgnoreCase);
        var installed = new Dictionary<string, IDictionary<string, PackageVersion>>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            foreach (var restored in node.Packages.Values)
            {
                var framework = node.Context.TargetFramework;
                var version = restored.GetVersion(x => x.Version);
                AddVersion(versions, restored.Package.Name, framework, version);
                if (restored.Package.IsReferenced)
                {
                    AddVersion(installed, restored.Package.Name, framework, version);
                }
            }
        }

        return new PackageBaselines(versions, installed);
    }

    private static void AddVersion(
        Dictionary<string, IDictionary<string, PackageVersion>> versions,
        string packageName,
        string framework,
        PackageVersion version
    )
    {
        if (!versions.TryGetValue(packageName, out var frameworks))
        {
            frameworks = new Dictionary<string, PackageVersion>();
            versions.Add(packageName, frameworks);
        }

        if (!frameworks.TryGetValue(framework, out var current) || version < current)
        {
            frameworks[framework] = version;
        }
    }

    private async Task ProcessDependenciesToCheckAsync(
        IgnoreResolver ignoreResolver,
        PackageBaselines currentPackageVersionsPerTargetFramework,
        IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> packageFlags,
        Queue<(Package Package, IReadOnlyCollection<NugetTargetFramework> NugetTargetFrameworks)> dependenciesToCheck,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        NugetUpdaterContext context,
        IDictionary<(Package Package, NugetTargetFramework TargetFramework), List<Package>> dependentPackages,
        IDictionary<Package, PackageVersionWithDependencySets?> packagesMetadata,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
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
                    dependentPackages
                );
            }
        }
    }

    private void ProcessPackageMetadata(
        IgnoreResolver ignoreResolver,
        PackageBaselines currentPackageVersionsPerTargetFramework,
        Package package,
        IReadOnlyCollection<NugetTargetFramework> targetFrameworks,
        PackageVersionWithDependencySets packageVersion,
        IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> packageFlags,
        Queue<(Package Package, IReadOnlyCollection<NugetTargetFramework> NugetTargetFrameworks)> dependenciesToCheck,
        IDictionary<(Package Package, NugetTargetFramework TargetFramework), List<Package>> dependentPackages
    )
    {
        foreach (var dependencySet in targetFrameworksResolver.GetPreferredDependencySets(packageVersion.DependencySets, targetFrameworks))
        {
            var dependencies = dependencyUpdateProcessor.ProcessDependencySet(
                ignoreResolver,
                currentPackageVersionsPerTargetFramework,
                packageFlags,
                dependenciesToCheck,
                dependencySet
            );

            foreach (var dependency in dependencies)
            {
                var key = (dependency, new NugetTargetFramework(dependencySet.TargetFramework));
                if (!dependentPackages.TryGetValue(key, out var dependents))
                {
                    dependents = [];
                    dependentPackages[key] = dependents;
                }

                dependents.Add(package);
            }
        }
    }

    /// <summary>
    /// Marks every package that reaches an ignored dependency in the same target framework, and all remaining packages as valid.
    /// </summary>
    private static void ResolveUnknownFlags(
        IReadOnlyDictionary<(Package Package, NugetTargetFramework TargetFramework), List<Package>> dependentPackages,
        IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> packageFlags
    )
    {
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
            if (!dependentPackages.TryGetValue(ignoredPackage, out var dependents))
            {
                continue;
            }

            foreach (var dependent in dependents)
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
