using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Tracks the versions changed by one group of updates, and checks further updates against them.
/// </summary>
public sealed class PackageVersionSet(
    ProjectGraph projectGraph,
    IReadOnlyDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>> packageDependencies
)
{
    private readonly Dictionary<PackageDeclaration, NugetUpdateCandidate> _updates = [];

    public void SetVersion(NugetUpdateCandidate candidate) =>
        _updates[PackageDeclaration.Create(candidate.NugetDependency)] = candidate;

    /// <summary>
    /// Finds a project that uses a lower version of a package than the update requires, directly or through its dependencies.
    /// </summary>
    public VersionConflict? FindConflict(NugetUpdateCandidate candidate)
    {
        var declaration = PackageDeclaration.Create(candidate.NugetDependency);

        foreach (var node in projectGraph.GetNodes(declaration))
        {
            var targetFramework = new NugetTargetFramework(node.Context.TargetFramework);
            var updatedPackageDepth = node.Packages[declaration.PackageName].Depth;
            var visitedPackages = new HashSet<Package>();
            var requiredPackages = new Queue<(Package Package, int Distance)>(
                GetDependencies(candidate, node)
                    .Where(x => x.MinVersion is not null)
                    .Select(x => (new Package(x.Id, x.MinVersion!), 1))
            );

            while (requiredPackages.TryDequeue(out var requiredPackage))
            {
                var (package, distance) = requiredPackage;
                if (!visitedPackages.Add(package))
                {
                    continue;
                }

                if (
                    node.Packages.TryGetValue(package.Name, out var restoredPackage)
                    && (restoredPackage.Depth is null || updatedPackageDepth is null || restoredPackage.Depth < updatedPackageDepth + distance)
                )
                {
                    var currentVersion = GetVersion(restoredPackage);
                    if (package.Version > currentVersion)
                    {
                        return new VersionConflict(node.Context, package, currentVersion);
                    }

                    // The project uses its own version, so the dependencies of the required version are not restored
                    continue;
                }

                foreach (var dependency in packageDependencies.GetValueOrDefault((package, targetFramework)) ?? [])
                {
                    if (dependency.MinVersion is { } minVersion)
                    {
                        requiredPackages.Enqueue((new Package(dependency.Id, minVersion), distance + 1));
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Finds a package that supports the current version of the updated package, but not the new one.
    /// </summary>
    public (ProjectContext Context, Package Dependent)? FindUnsupportedDependent(NugetUpdateCandidate candidate)
    {
        var declaration = PackageDeclaration.Create(candidate.NugetDependency);

        foreach (var node in projectGraph.GetNodes(declaration))
        {
            var currentVersion = node.Packages[declaration.PackageName].Package.Version;

            foreach (var dependent in node.Packages.Values)
            {
                var dependentPackage = new Package(dependent.Package.Name, GetVersion(dependent));
                var dependencies = GetUpdate(dependent) is { } update
                    ? GetDependencies(update, node)
                    : packageDependencies.GetValueOrDefault((dependentPackage, new NugetTargetFramework(node.Context.TargetFramework))) ?? [];

                if (
                    dependencies.Any(x =>
                        string.Equals(x.Id, declaration.PackageName, StringComparison.OrdinalIgnoreCase)
                        && IsAboveMaximum(candidate.PossiblePackageVersion.PackageVersion, x)
                        && !IsAboveMaximum(currentVersion, x)
                    )
                )
                {
                    return (node.Context, dependentPackage);
                }
            }
        }

        return null;
    }

    private static bool IsAboveMaximum(PackageVersion version, PackageDependencyInfo dependency) =>
        dependency.MaxVersion is { } maxVersion
        && (dependency.IncludeMaxVersion ? version > maxVersion : version >= maxVersion);

    private static IEnumerable<PackageDependencyInfo> GetDependencies(NugetUpdateCandidate candidate, ProjectNode node) =>
        candidate.PossiblePackageVersion.CompatibleDependencySets
            .Where(x => x.TargetFramework == node.Context.TargetFramework)
            .SelectMany(x => x.Packages);

    private NugetUpdateCandidate? GetUpdate(RestoredPackage restoredPackage) =>
        restoredPackage.Package.Declaration is { } declaration ? _updates.GetValueOrDefault(declaration) : null;

    private PackageVersion GetVersion(RestoredPackage restoredPackage) =>
        GetUpdate(restoredPackage)?.PossiblePackageVersion.PackageVersion ?? restoredPackage.Package.Version;
}
