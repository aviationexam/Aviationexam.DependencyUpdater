using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Works out which package versions NuGet restores for one target framework of a project, and which of them do not fit together.
/// </summary>
/// <remarks>
/// NuGet uses these rules:
/// <list type="bullet">
/// <item>A package referenced by a project replaces the versions required deeper below that project, even when it is lower.</item>
/// <item>A central version of a project with transitive pinning replaces the versions required anywhere below that project.</item>
/// <item>From the remaining requirements of a package, the highest version is restored.</item>
/// </list>
/// </remarks>
public sealed class RestoreResolver(
    ProjectGraph projectGraph,
    PackageCatalog packageCatalog
)
{
    // The versions depend on each other, so they are resolved repeatedly. NuGet reports a cycle when they do not settle
    private const int MaxIterations = 50;

    // The number of paths to a package can grow exponentially with the depth of the graph
    private const int MaxVisitedDependents = 20_000;

    /// <param name="project">The restored project</param>
    /// <param name="updates">Versions that replace the declared ones</param>
    /// <returns>The problems and packages of every restore that is possible when it is unknown which declarations apply.</returns>
    public RestoreResult Restore(
        EvaluatedProject project,
        IReadOnlyDictionary<PackageDeclaration, PackageVersion> updates
    )
    {
        var alternatives = projectGraph.GetRestoredPackages(project).Select(x => x.Alternatives.Count).DefaultIfEmpty().Max();
        var results = Enumerable.Range(0, alternatives + 1).Select(x => Restore(project, updates, alternativeIndex: x)).ToList();

        return new RestoreResult(
            [.. results.SelectMany(x => x.Problems).DistinctBy(x => x.Key)],
            results.Exists(x => x.PackageNames is null)
                ? null
                : results.SelectMany(x => x.PackageNames!).ToHashSet(StringComparer.OrdinalIgnoreCase)
        );
    }

    /// <param name="project">The restored project</param>
    /// <param name="updates">Versions that replace the declared ones</param>
    /// <param name="alternativeIndex">Selects the version of each package from its possible ones, the last one when a package has fewer</param>
    private RestoreResult Restore(
        EvaluatedProject project,
        IReadOnlyDictionary<PackageDeclaration, PackageVersion> updates,
        int alternativeIndex
    )
    {
        var resolution = Resolution.Create();

        for (var i = 0; i < MaxIterations; i++)
        {
            var previousPackages = resolution.Packages;
            if (Resolve(project, updates, alternativeIndex, previousPackages) is not { } nextResolution)
            {
                break;
            }

            resolution = nextResolution;

            if (HaveSameVersions(previousPackages, resolution.Packages))
            {
                return new RestoreResult(
                    [.. GetProblems(project, resolution)],
                    resolution.Packages.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                );
            }
        }

        var problem = new RestoreProblem(
            ERestoreProblem.UnknownVersions,
            project.Context,
            project.Context.ProjectPath,
            Package: null,
            RequiredVersion: null,
            DependentDeclarations: [],
            PackageDeclarations: []
        );

        return new RestoreResult([problem], PackageNames: null);
    }

    private static bool HaveSameVersions(
        Dictionary<string, ResolvedPackage> first,
        Dictionary<string, ResolvedPackage> second
    ) => first.Count == second.Count && first.All(x => second.TryGetValue(x.Key, out var package) && package.Version == x.Value.Version);

    /// <summary>
    /// Walks the dependencies of the project with the versions found by the previous walk, and collects the versions required by them.
    /// </summary>
    /// <returns>Null when the graph is too large.</returns>
    private Resolution? Resolve(
        EvaluatedProject project,
        IReadOnlyDictionary<PackageDeclaration, PackageVersion> updates,
        int alternativeIndex,
        Dictionary<string, ResolvedPackage> previousPackages
    )
    {
        var targetFramework = new NugetTargetFramework(project.Context.TargetFramework);
        var resolution = Resolution.Create();
        var visitedScopes = new Dictionary<string, List<ImmutableHashSet<string>>>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Queue<Dependent>();
        var pinnedPackages = project.Packages.Values
            .Select(GetPossiblePackage)
            .Where(x => !x.IsReferenced)
            .ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);

        var restoredProjectScope = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase, [.. project.Packages.Keys]);

        VisitProject(project, ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase), isRestoredProject: true);

        for (var visitedDependents = 0; dependents.TryDequeue(out var dependent); visitedDependents++)
        {
            if (visitedDependents == MaxVisitedDependents)
            {
                return null;
            }

            if (dependent.Reference is { } reference)
            {
                if (projectGraph.GetReferencedProject(reference, project.Context.TargetFramework) is { } referencedProject)
                {
                    VisitProject(referencedProject, dependent.Scope, isRestoredProject: false);
                }
            }
            else
            {
                VisitPackage(dependent);
            }
        }

        return resolution;

        void VisitProject(EvaluatedProject visitedProject, ImmutableHashSet<string> scope, bool isRestoredProject)
        {
            var path = visitedProject.Context.ProjectPath;
            if (!TryVisit(path, scope))
            {
                return;
            }

            var packages = visitedProject.Packages.Values.Select(GetPossiblePackage).Where(x => x.IsReferenced && (isRestoredProject || !x.IsPrivate)).ToList();
            var childScope = isRestoredProject ? restoredProjectScope : scope.Union(packages.Select(x => x.Name));

            foreach (var package in packages)
            {
                var version = GetVersion(package);
                ImmutableList<PackageDeclaration> declarations = package.Declaration is null ? [] : [package.Declaration];
                AddRequirement(path, new PackageDependencyInfo(package.Name, version), declarations, scope, childScope);
            }

            foreach (var projectReference in visitedProject.ProjectReferences.Where(x => isRestoredProject || !x.IsPrivate))
            {
                dependents.Enqueue(new Dependent(projectReference.ProjectPath, projectReference, RequiredVersion: null, childScope));
            }
        }

        void VisitPackage(Dependent dependent)
        {
            // The first walk does not know the final version of a package yet
            var package = previousPackages.GetValueOrDefault(dependent.Name) ?? resolution.Packages[dependent.Name];

            // NuGet ignores a requirement of a lower version than the restored one, together with everything below it
            if (dependent.RequiredVersion is not { } requiredVersion || requiredVersion < package.Version || !TryVisit(dependent.Name, dependent.Scope))
            {
                return;
            }

            var isDeclared = string.Equals(package.Declarations.FirstOrDefault()?.PackageName, dependent.Name, StringComparison.OrdinalIgnoreCase);
            var dependencies = packageCatalog.GetDependencies(
                new Package(dependent.Name, package.Version), targetFramework, allowNetFrameworkFallback: !isDeclared
            );

            if (dependencies is null)
            {
                resolution.UnsupportedPackages.Add(dependent.Name);
                return;
            }

            var childScope = dependent.Scope.Union(dependencies.Where(x => x.MinVersion is not null).Select(x => x.Id));

            foreach (var dependency in dependencies)
            {
                AddRequirement(dependent.Name, dependency, package.Declarations, dependent.Scope, childScope);
            }
        }

        void AddRequirement(
            string dependentName,
            PackageDependencyInfo dependency,
            ImmutableList<PackageDeclaration> declarations,
            ImmutableHashSet<string> scope,
            ImmutableHashSet<string> childScope
        )
        {
            resolution.Requirements.Add(new Requirement(dependentName, dependency, declarations));

            if (pinnedPackages.TryGetValue(dependency.Id, out var pinnedPackage))
            {
                // The declaration that needs the pinned package first is also a reason why it is restored
                var pinnedVersion = GetVersion(pinnedPackage);
                resolution.Packages.TryAdd(
                    dependency.Id,
                    new ResolvedPackage(pinnedVersion, pinnedPackage.Declaration is null ? declarations : declarations.Insert(0, pinnedPackage.Declaration))
                );
                dependents.Enqueue(new Dependent(dependency.Id, Reference: null, pinnedVersion, restoredProjectScope));
                return;
            }

            if (dependency.MinVersion is not { } minVersion || scope.Contains(dependency.Id))
            {
                return;
            }

            if (!resolution.Packages.TryGetValue(dependency.Id, out var resolvedPackage) || resolvedPackage.Version < minVersion)
            {
                resolution.Packages[dependency.Id] = new ResolvedPackage(minVersion, declarations);
            }

            dependents.Enqueue(new Dependent(dependency.Id, Reference: null, minVersion, childScope));
        }

        // A smaller scope replaces fewer dependencies, so the walk with a larger one cannot find anything new
        bool TryVisit(string name, ImmutableHashSet<string> scope)
        {
            if (!visitedScopes.TryGetValue(name, out var scopes))
            {
                scopes = [];
                visitedScopes[name] = scopes;
            }

            if (scopes.Exists(x => ReferenceEquals(x, scope) || (x.Count <= scope.Count && x.All(scope.Contains))))
            {
                return false;
            }

            scopes.Add(scope);

            return true;
        }

        ProjectPackage GetPossiblePackage(ProjectPackage package) => alternativeIndex == 0 || package.Alternatives.Count == 0
            ? package
            : package.Alternatives[Math.Min(alternativeIndex, package.Alternatives.Count) - 1];

        PackageVersion GetVersion(ProjectPackage package) =>
            package.Declaration is { } declaration && updates.TryGetValue(declaration, out var version) ? version : package.Version;
    }

    private static IEnumerable<RestoreProblem> GetProblems(EvaluatedProject project, Resolution resolution)
    {
        foreach (var (dependentName, dependency, declarations) in resolution.Requirements)
        {
            if (!resolution.Packages.TryGetValue(dependency.Id, out var package))
            {
                continue;
            }

            ERestoreProblem? problem = dependency.MinVersion is { } minVersion && package.Version < minVersion
                ? ERestoreProblem.VersionTooLow
                : IsAboveMaximum(package.Version, dependency)
                    ? ERestoreProblem.VersionTooHigh
                    : null;

            if (problem is not null)
            {
                yield return new RestoreProblem(
                    problem.Value,
                    project.Context,
                    dependentName,
                    new Package(dependency.Id, package.Version),
                    problem is ERestoreProblem.VersionTooLow ? dependency.MinVersion : dependency.MaxVersion,
                    declarations,
                    package.Declarations
                );
            }
        }

        foreach (var packageName in resolution.UnsupportedPackages)
        {
            var package = resolution.Packages[packageName];

            yield return new RestoreProblem(
                ERestoreProblem.UnsupportedTargetFramework,
                project.Context,
                packageName,
                new Package(packageName, package.Version),
                RequiredVersion: null,
                package.Declarations,
                package.Declarations
            );
        }
    }

    private static bool IsAboveMaximum(PackageVersion version, PackageDependencyInfo dependency) =>
        dependency.MaxVersion is { } maxVersion
        && (dependency.IncludeMaxVersion ? version > maxVersion : version >= maxVersion);

    /// <param name="Name">The package name or the project path</param>
    /// <param name="Reference">The reference, when the dependent is a project</param>
    /// <param name="RequiredVersion">The required version, when the dependent is a package</param>
    /// <param name="Scope">Packages whose version is decided nearer to the restored project</param>
    private sealed record Dependent(
        string Name,
        ProjectReference? Reference,
        PackageVersion? RequiredVersion,
        ImmutableHashSet<string> Scope
    );

    private sealed record Requirement(
        string DependentName,
        PackageDependencyInfo Dependency,
        ImmutableList<PackageDeclaration> Declarations
    );

    private sealed record ResolvedPackage(
        PackageVersion Version,
        ImmutableList<PackageDeclaration> Declarations
    );

    private sealed record Resolution(
        Dictionary<string, ResolvedPackage> Packages,
        List<Requirement> Requirements,
        HashSet<string> UnsupportedPackages
    )
    {
        public static Resolution Create() => new(new Dictionary<string, ResolvedPackage>(StringComparer.OrdinalIgnoreCase), [], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }
}
