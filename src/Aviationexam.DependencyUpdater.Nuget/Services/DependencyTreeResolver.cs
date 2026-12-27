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

namespace Aviationexam.DependencyUpdater.Nuget.Services;

/// <summary>
/// Walks the dependency tree of each project, to find the target frameworks in which centrally declared packages are restored.
/// </summary>
public sealed class DependencyTreeResolver(
    IDependencyVersionsFetcher dependencyVersionsFetcher,
    TargetFrameworksResolver targetFrameworksResolver,
    ILogger<DependencyTreeResolver> logger
)
{
    /// <returns>
    /// The context in which central versions also have the target frameworks that reach them transitively.
    /// Unconditional versions also have <see cref="NugetTargetFramework.Any"/>, because an update can reach another framework.
    /// </returns>
    public async Task<NugetUpdaterContext> ResolveTargetFrameworksAsync(
        NugetUpdaterContext context,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        if (!context.Dependencies.Any(IsCentralVersion))
        {
            return context;
        }

        var reachedTargetFrameworks = await WalkTreesAsync(context, sourceRepositories, cachingConfiguration, cancellationToken);

        return context with
        {
            Dependencies =
            [
                .. context.Dependencies.Select(MergeTargetFrameworks),
            ],
        };

        NugetDependency MergeTargetFrameworks(NugetDependency dependency)
        {
            if (!IsCentralVersion(dependency))
            {
                return dependency;
            }

            var reached = reachedTargetFrameworks.GetValueOrDefault(PackageDeclaration.Create(dependency)) ?? [];
            var unconditional = IsUnconditionalCentralVersion(dependency);
            var removeFallback = unconditional || reached.Any(x => x != NugetTargetFramework.Any);
            return dependency with
            {
                TargetFrameworks =
                [
                    .. dependency.TargetFrameworks
                        .Union(reached)
                        .Where(x => !removeFallback || x != NugetTargetFramework.Any)
                        .OrderBy(x => x.TargetFramework, StringComparer.Ordinal),
                    .. unconditional ? [NugetTargetFramework.Any] : Array.Empty<NugetTargetFramework>(),
                ],
            };
        }
    }

    private static bool IsCentralVersion(
        NugetDependency dependency
    ) => dependency.NugetFile.Type is ENugetFileType.DirectoryPackagesProps
        && dependency.NugetPackage is NugetPackageVersion;

    private static bool IsUnconditionalCentralVersion(
        NugetDependency dependency
    ) => dependency.NugetPackage is NugetPackageVersion { Condition: null or "" }
        && dependency.DeclarationConditions is null or { Count: 0 };

    private async Task<IReadOnlyDictionary<PackageDeclaration, HashSet<NugetTargetFramework>>> WalkTreesAsync(
        NugetUpdaterContext context,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var reachedTargetFrameworks = new Dictionary<PackageDeclaration, HashSet<NugetTargetFramework>>();
        var packagesMetadata = new ConcurrentDictionary<Package, PackageVersionWithDependencySets?>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
            CancellationToken = cancellationToken,
        };

        var level = context.Projects
            .SelectMany(project => project.Packages.Values
                .Where(x => x.IsReferenced)
                .SelectMany(x => x.PossiblePackages)
                .Select(x => new TreeNode(project, new Package(x.Name, x.Version)))
            )
            .ToHashSet();
        var visitedNodes = level.ToHashSet();

        while (level.Count > 0)
        {
            await ProcessCollectionHelper.ForEachAsync(
                level.Select(x => x.Package).Distinct().Where(x => !packagesMetadata.ContainsKey(x)).ToList(),
                parallelOptions,
                async (package, token) => packagesMetadata[package] = await FetchMetadataAsync(context, package, sourceRepositories, cachingConfiguration, token)
            );

            var nextLevel = new HashSet<TreeNode>();

            foreach (var (project, package) in level)
            {
                if (packagesMetadata[package] is not { } metadata)
                {
                    continue;
                }

                var targetFramework = new NugetTargetFramework(project.Context.TargetFramework);
                var dependencies = targetFrameworksResolver
                    .GetPreferredDependencySets(metadata.DependencySets, [targetFramework])
                    .SelectMany(x => x.Packages);

                foreach (var dependency in dependencies)
                {
                    if (!project.Packages.TryGetValue(dependency.Id, out var declaredPackage))
                    {
                        if (dependency.MinVersion is { } minVersion)
                        {
                            nextLevel.Add(new TreeNode(project, new Package(dependency.Id, minVersion)));
                        }

                        continue;
                    }

                    // The walk already starts from the versions of direct references
                    if (declaredPackage.IsReferenced)
                    {
                        continue;
                    }

                    foreach (var declaration in declaredPackage.Declarations)
                    {
                        if (!reachedTargetFrameworks.TryGetValue(declaration, out var targetFrameworks))
                        {
                            targetFrameworks = [];
                            reachedTargetFrameworks[declaration] = targetFrameworks;
                        }

                        targetFrameworks.Add(targetFramework);
                    }

                    nextLevel.UnionWith(declaredPackage.PossiblePackages.Select(x => new TreeNode(project, new Package(x.Name, x.Version))));
                }
            }

            nextLevel.ExceptWith(visitedNodes);
            visitedNodes.UnionWith(nextLevel);
            level = nextLevel;
        }

        return reachedTargetFrameworks;
    }

    /// <returns>Null when the package is not available, so the dependencies of other packages are still checked.</returns>
    private async Task<PackageVersionWithDependencySets?> FetchMetadataAsync(
        NugetUpdaterContext context,
        Package package,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await dependencyVersionsFetcher.FetchPackageMetadataAsync(
                package,
                [.. context.GetSourcesForPackage(package.Name, logger)],
                sourceRepositories,
                cachingConfiguration,
                cancellationToken
            );
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(ex, "Error reading dependencies of {PackageName} version {Version}", package.Name, package.Version.GetSerializedVersion());
            }

            return null;
        }
    }

    private sealed record TreeNode(EvaluatedProject Project, Package Package);
}
