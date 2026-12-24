using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Tracks the versions changed by one group of updates, and checks further updates against them.
/// </summary>
public sealed class PackageVersionSet(
    ProjectGraph projectGraph,
    IReadOnlyDictionary<Package, PackageVersionWithDependencySets?> packagesMetadata
)
{
    private readonly Dictionary<PackageDeclaration, PossiblePackageVersion> _updates = [];
    private readonly Dictionary<PackageDeclaration, HashSet<ProjectNode>> _newConsumers = [];
    private readonly TargetFrameworksResolver _frameworks = new();

    public void SetVersion(NugetUpdateCandidate candidate)
    {
        _updates[PackageDeclaration.Create(candidate.NugetDependency)] = candidate.PossiblePackageVersion;
        foreach (var (node, _, dependency) in GetRequirements(candidate))
        {
            if (dependency.Package.IsReferenced)
            {
                continue;
            }

            foreach (var declaration in dependency.Package.Declarations)
            {
                if (!_newConsumers.TryGetValue(declaration, out var consumers))
                {
                    consumers = [];
                    _newConsumers.Add(declaration, consumers);
                }

                consumers.Add(node);
            }
        }
    }

    /// <summary>
    /// Finds a project that uses a lower version of a package than the update requires, directly or through its dependencies.
    /// </summary>
    public VersionConflict? FindConflict(NugetUpdateCandidate candidate)
    {
        PackageVersion updatedVersion = candidate.PossiblePackageVersion.PackageVersion;
        var declaration = PackageDeclaration.Create(candidate.NugetDependency);
        foreach (var (node, replacement) in projectGraph.GetReplacements(declaration))
        {
            var currentVersion = replacement.GetVersion(x => x.Declaration == declaration ? updatedVersion : GetVersion(x));
            if (updatedVersion > currentVersion)
            {
                return new VersionConflict(node.Context, new Package(replacement.Package.Name, updatedVersion), currentVersion);
            }
        }

        foreach (var (node, dependency, restoredPackage) in GetRequirements(candidate))
        {
            if (dependency.MinVersion is { } minVersion && !restoredPackage.IsInherited)
            {
                var currentVersion = restoredPackage.GetVersion(GetVersion);
                if (minVersion > currentVersion)
                {
                    return new VersionConflict(node.Context, new Package(dependency.Id, minVersion), currentVersion);
                }
            }
        }

        return null;
    }

    private IEnumerable<(ProjectNode Node, PackageDependencyInfo Requirement, RestoredPackage Dependency)> GetRequirements(
        NugetUpdateCandidate candidate
    )
    {
        var declaration = PackageDeclaration.Create(candidate.NugetDependency);
        foreach (var node in projectGraph.GetNodes(declaration).Union(_newConsumers.GetValueOrDefault(declaration) ?? []))
        {
            var visited = new HashSet<PackageDeclaration> { declaration };
            var visitedPackages = new HashSet<Package>();
            var pending = new Queue<PossiblePackageVersion>();
            pending.Enqueue(candidate.PossiblePackageVersion);
            while (pending.TryDequeue(out var current))
            {
                var framework = node.Context.TargetFramework;
                var group = current.CompatibleDependencySets.FirstOrDefault(x => x.TargetFramework == framework)
                    ?? _frameworks.GetPreferredDependencySets(current.PackageVersion.DependencySets, [new(framework)]).FirstOrDefault();
                foreach (var dependency in group?.Packages ?? [])
                {
                    var restored = node.Packages.GetValueOrDefault(dependency.Id);

                    // The project does not set the version itself, so NuGet restores the required version with its dependencies
                    if (
                        dependency.MinVersion is { } minVersion
                        && (restored is null || (restored.IsInherited && minVersion > restored.GetVersion(GetVersion)))
                        && new Package(dependency.Id, minVersion) is var requiredPackage
                        && visitedPackages.Add(requiredPackage)
                        && packagesMetadata.GetValueOrDefault(requiredPackage) is { } metadata
                    )
                    {
                        pending.Enqueue(new PossiblePackageVersion(metadata, []));
                    }

                    if (restored is null)
                    {
                        continue;
                    }

                    yield return (node, dependency, restored);

                    // A newly reached pin can itself have been updated earlier in this group.
                    if (!restored.Package.IsReferenced)
                    {
                        foreach (var pin in restored.Package.Declarations)
                        {
                            if (_updates.TryGetValue(pin, out var update) && visited.Add(pin))
                            {
                                pending.Enqueue(update);
                            }
                        }
                    }
                }
            }
        }
    }

    private PackageVersion GetVersion(
        ProjectPackage package
    ) => package.Declaration is { } declaration && _updates.TryGetValue(declaration, out var update)
        ? update.PackageVersion
        : package.Version;
}
