using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Tracks the versions changed by one group of updates, and checks further updates against them.
/// </summary>
public sealed class PackageVersionSet(
    ProjectGraph projectGraph
)
{
    private readonly Dictionary<PackageDeclaration, PackageVersion> _updatedVersions = [];

    public void SetVersion(NugetUpdateCandidate candidate) =>
        _updatedVersions[PackageDeclaration.Create(candidate.NugetDependency)] = candidate.PossiblePackageVersion.PackageVersion;

    /// <summary>
    /// Finds a project that uses a lower version of a package than the update requires.
    /// </summary>
    public VersionConflict? FindConflict(NugetUpdateCandidate candidate)
    {
        var declaration = PackageDeclaration.Create(candidate.NugetDependency);

        foreach (var node in projectGraph.GetNodes(declaration))
        {
            var updatedPackage = node.Packages[declaration.PackageName];
            var dependencies = candidate.PossiblePackageVersion.CompatibleDependencySets
                .Where(x => x.TargetFramework == node.Context.TargetFramework)
                .SelectMany(x => x.Packages);

            foreach (var dependency in dependencies)
            {
                if (
                    dependency.MinVersion is { } minVersion
                    && node.Packages.TryGetValue(dependency.Id, out var restoredPackage)
                    && IsNearerThanDependenciesOf(restoredPackage, updatedPackage)
                    && GetVersion(restoredPackage) is var currentVersion
                    && minVersion > currentVersion
                )
                {
                    return new VersionConflict(node.Context, new Package(dependency.Id, minVersion), currentVersion);
                }
            }
        }

        return null;
    }

    private static bool IsNearerThanDependenciesOf(RestoredPackage package, RestoredPackage updatedPackage) =>
        package.Depth is null || updatedPackage.Depth is null || package.Depth <= updatedPackage.Depth;

    private PackageVersion GetVersion(RestoredPackage restoredPackage) =>
        restoredPackage.Package.Declaration is { } declaration && _updatedVersions.TryGetValue(declaration, out var updatedVersion)
            ? updatedVersion
            : restoredPackage.Package.Version;
}
