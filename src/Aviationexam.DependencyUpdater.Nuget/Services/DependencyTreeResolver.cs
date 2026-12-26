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
    /// The context in which each unconditional central version also has the target frameworks that reach it transitively,
    /// and <see cref="NugetTargetFramework.Any"/>, because an update can bring the package to another target framework.
    /// </returns>
    public async Task<NugetUpdaterContext> ResolveTargetFrameworksAsync(
        NugetUpdaterContext context,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        if (!context.Dependencies.Any(IsUnconditionalCentralVersion))
        {
            return context;
        }

        var reachedTargetFrameworks = await WalkTreesAsync(context, sourceRepositories, cachingConfiguration, cancellationToken);

        return context with
        {
            Dependencies =
            [
                .. context.Dependencies.Select(x => IsUnconditionalCentralVersion(x)
                    ? x with
                    {
                        TargetFrameworks =
                        [
                            .. x.TargetFrameworks
                                .Union(reachedTargetFrameworks.GetValueOrDefault(PackageDeclaration.Create(x)) ?? [])
                                .Where(y => y != NugetTargetFramework.Any)
                                .OrderBy(y => y.TargetFramework, StringComparer.Ordinal),
                            NugetTargetFramework.Any,
                        ],
                    }
                    : x
                ),
            ],
        };
    }

    private static bool IsUnconditionalCentralVersion(NugetDependency dependency) =>
        dependency.NugetFile.Type is ENugetFileType.DirectoryPackagesProps
        && dependency.NugetPackage is NugetPackageVersion { Condition: null or "" };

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

        var level = new HashSet<TreeNode>();
        foreach (var project in context.ProjectGraph.Projects.Select(x => CreateRestoredProject(context.ProjectGraph, x)))
        {
            foreach (var package in project.Packages.Values.Where(x => x.IsReferenced))
            {
                AddReachedTargetFramework(package, project.TargetFramework);
                level.UnionWith(package.PossiblePackages.Select(x => new TreeNode(project, new Package(x.Name, x.Version))));
            }
        }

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

                var dependencies = targetFrameworksResolver
                    .GetPreferredDependencySets(metadata.DependencySets, [project.TargetFramework])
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

                    AddReachedTargetFramework(declaredPackage, project.TargetFramework);
                    nextLevel.UnionWith(declaredPackage.PossiblePackages.Select(x => new TreeNode(project, new Package(x.Name, x.Version))));
                }
            }

            nextLevel.ExceptWith(visitedNodes);
            visitedNodes.UnionWith(nextLevel);
            level = nextLevel;
        }

        return reachedTargetFrameworks;

        void AddReachedTargetFramework(ProjectPackage package, NugetTargetFramework targetFramework)
        {
            foreach (var declaration in package.Declarations)
            {
                if (!reachedTargetFrameworks.TryGetValue(declaration, out var targetFrameworks))
                {
                    targetFrameworks = [];
                    reachedTargetFrameworks[declaration] = targetFrameworks;
                }

                targetFrameworks.Add(targetFramework);
            }
        }
    }

    /// <summary>
    /// Combines the packages of the project and of the projects it references. The version declared by the project itself is used.
    /// </summary>
    private static RestoredProject CreateRestoredProject(ProjectGraph projectGraph, EvaluatedProject project)
    {
        var packages = new Dictionary<string, ProjectPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in projectGraph.GetRestoredPackages(project))
        {
            if (!packages.TryAdd(package.Name, package) && package.IsReferenced)
            {
                packages[package.Name] = packages[package.Name] with { IsReferenced = true };
            }
        }

        return new RestoredProject(new NugetTargetFramework(project.Context.TargetFramework), packages);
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

    private sealed class RestoredProject(NugetTargetFramework targetFramework, IReadOnlyDictionary<string, ProjectPackage> packages)
    {
        public NugetTargetFramework TargetFramework { get; } = targetFramework;

        public IReadOnlyDictionary<string, ProjectPackage> Packages { get; } = packages;
    }

    private sealed record TreeNode(RestoredProject Project, Package Package);
}
