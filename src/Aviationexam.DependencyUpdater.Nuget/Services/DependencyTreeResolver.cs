using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Aviationexam.DependencyUpdater.Nuget.Services;

/// <summary>
/// Walks the dependency tree of each project, to find the target frameworks in which centrally declared packages are restored. It assumes that central versions also apply to transitive dependencies.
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
                                .Union(reachedTargetFrameworks.GetValueOrDefault(x) ?? [])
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

    private async Task<IReadOnlyDictionary<NugetDependency, HashSet<NugetTargetFramework>>> WalkTreesAsync(
        NugetUpdaterContext context,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    )
    {
        var centralVersions = context.Dependencies
            .Where(x => x.NugetFile.Type is ENugetFileType.DirectoryPackagesProps)
            .ToLookup(x => x.NugetPackage.GetPackageName(), StringComparer.OrdinalIgnoreCase);
        var centralFiles = context.ProjectReferences
            .Select(x => x.ProjectPath)
            .Distinct()
            .ToDictionary(x => x, x => GetCentralFiles(context.CentralPackageFiles, x));
        var reachedTargetFrameworks = new Dictionary<NugetDependency, HashSet<NugetTargetFramework>>();
        var packagesMetadata = new ConcurrentDictionary<Package, PackageVersionWithDependencySets?>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
            CancellationToken = cancellationToken,
        };

        var directReferences = context.ProjectReferences
            .SelectMany(x => x.Reference.TargetFrameworks.Select(targetFramework => (
                Project: new ProjectTarget(x.ProjectPath, targetFramework),
                x.Reference
            )))
            .ToLookup(x => x.Project, x => x.Reference);
        var directReferenceNames = directReferences.ToDictionary(
            x => x.Key,
            x => x.Select(reference => reference.NugetPackage.GetPackageName()).ToHashSet(StringComparer.OrdinalIgnoreCase)
        );

        var level = directReferences
            .SelectMany(x => x.SelectMany(reference => reference.NugetPackage.GetVersion() is { } version
                ? [new TreeNode(x.Key, new Package(reference.NugetPackage.GetPackageName(), version))]
                : GetCentralVersions(centralVersions, centralFiles, reference.NugetPackage.GetPackageName(), x.Key).SelectMany(central => GetNodes(central, x.Key))
            ))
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

                var dependencies = targetFrameworksResolver
                    .GetPreferredDependencySets(metadata.DependencySets, [project.TargetFramework])
                    .SelectMany(x => x.Packages)
                    // The walk already starts from the versions of direct references
                    .Where(x => !directReferenceNames[project].Contains(x.Id));

                foreach (var dependency in dependencies)
                {
                    var applicableVersions = GetCentralVersions(centralVersions, centralFiles, dependency.Id, project);

                    foreach (var centralVersion in applicableVersions)
                    {
                        if (!reachedTargetFrameworks.TryGetValue(centralVersion, out var targetFrameworks))
                        {
                            targetFrameworks = [];
                            reachedTargetFrameworks[centralVersion] = targetFrameworks;
                        }

                        targetFrameworks.Add(project.TargetFramework);
                        nextLevel.UnionWith(GetNodes(centralVersion, project));
                    }

                    if (applicableVersions.Count == 0 && dependency.MinVersion is { } minVersion)
                    {
                        nextLevel.Add(new TreeNode(project, new Package(dependency.Id, minVersion)));
                    }
                }
            }

            nextLevel.ExceptWith(visitedNodes);
            visitedNodes.UnionWith(nextLevel);
            level = nextLevel;
        }

        return reachedTargetFrameworks;
    }

    /// <summary>
    /// Gets the central files that apply to the project: the nearest one, and the next one above for as long as a file has an import.
    /// The import is not evaluated, so an unrelated import can add a file, which only makes the checks stricter.
    /// </summary>
    private static IReadOnlySet<string> GetCentralFiles(
        IReadOnlyCollection<(string Path, bool HasImport)> centralPackageFiles,
        string projectPath
    )
    {
        var applicableFiles = new HashSet<string>();

        foreach (
            var (path, hasImport) in centralPackageFiles
                .Where(x => Path.GetDirectoryName(x.Path) is not { Length: > 0 } directory
                            || projectPath.StartsWith($"{directory}{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                )
                .OrderByDescending(x => x.Path.Length)
        )
        {
            applicableFiles.Add(path);

            if (!hasImport)
            {
                break;
            }
        }

        return applicableFiles;
    }

    /// <summary>
    /// Gets the declarations from the central files of the project, without those conditioned on another target framework.
    /// </summary>
    private static IReadOnlyCollection<NugetDependency> GetCentralVersions(
        ILookup<string, NugetDependency> centralVersions,
        IReadOnlyDictionary<string, IReadOnlySet<string>> centralFiles,
        string packageName,
        ProjectTarget project
    ) =>
    [
        .. centralVersions[packageName]
            .Where(x => centralFiles[project.ProjectPath].Contains(x.NugetFile.RelativePath))
            .Where(x => x.NugetPackage is not NugetPackageVersion { Condition.Length: > 0 } || x.TargetFrameworks.Contains(project.TargetFramework)),
    ];

    private static IEnumerable<TreeNode> GetNodes(NugetDependency centralVersion, ProjectTarget project) =>
        centralVersion.NugetPackage.GetVersion() is { } version
            ? [new TreeNode(project, new Package(centralVersion.NugetPackage.GetPackageName(), version))]
            : [];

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

    private sealed record ProjectTarget(string ProjectPath, NugetTargetFramework TargetFramework);

    private sealed record TreeNode(ProjectTarget Project, Package Package);
}
