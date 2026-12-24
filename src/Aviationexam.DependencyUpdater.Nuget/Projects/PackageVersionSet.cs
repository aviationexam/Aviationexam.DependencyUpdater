using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Tracks the versions changed by one group of updates, and checks further updates against them.
/// </summary>
public sealed class PackageVersionSet(
    ProjectGraph projectGraph,
    IReadOnlyDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<Package>> packageDependencies
)
{
    private readonly Dictionary<PackageDeclaration, PackageVersion> _updatedVersions = [];

    public void SetVersion(NugetUpdateCandidate candidate) =>
        _updatedVersions[PackageDeclaration.Create(candidate.NugetDependency)] = candidate.PossiblePackageVersion.PackageVersion;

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
                candidate.PossiblePackageVersion.CompatibleDependencySets
                    .Where(x => x.TargetFramework == targetFramework.TargetFramework)
                    .SelectMany(x => x.Packages)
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
                    requiredPackages.Enqueue((dependency, distance + 1));
                }
            }
        }

        return null;
    }

    private PackageVersion GetVersion(RestoredPackage restoredPackage) =>
        restoredPackage.Package.Declaration is { } declaration && _updatedVersions.TryGetValue(declaration, out var updatedVersion)
            ? updatedVersion
            : restoredPackage.Package.Version;
}
