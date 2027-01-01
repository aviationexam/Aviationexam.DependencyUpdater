using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using NuGet.Frameworks;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Knows which declared packages are restored together, for each target framework of each project.
/// </summary>
public sealed class ProjectGraph
{
    private readonly ILookup<string, EvaluatedProject> _projects;
    private readonly ILookup<PackageDeclaration, (ProjectNode Node, RestoredPackage Package)> _nodes;
    private readonly ILookup<PackageDeclaration, (ProjectNode Node, RestoredPackage Package)> _replacedDeclarations;
    private IReadOnlySet<(ProjectContext Context, PackageDeclaration Declaration)>? _reachedPins;

    public static ProjectGraph Empty { get; } = new([]);

    public IReadOnlyCollection<ProjectNode> Nodes { get; }

    public ProjectGraph(IReadOnlyCollection<EvaluatedProject> projects)
    {
        _projects = projects.ToLookup(x => x.Context.ProjectPath);

        var replacedDeclarations = new List<(PackageDeclaration Declaration, ProjectNode Node, RestoredPackage Package)>();
        Nodes = [.. projects.Select(x => CreateNode(x, replacedDeclarations))];
        _nodes = Nodes
            .SelectMany(node => node.Packages.Values
                .SelectMany(package => package.Package.Declarations.Distinct().Select(declaration => (Declaration: declaration, Node: node, Package: package)))
            )
            .ToLookup(x => x.Declaration, x => (x.Node, x.Package));
        _replacedDeclarations = replacedDeclarations.ToLookup(x => x.Declaration, x => (x.Node, x.Package));
    }

    /// <summary>
    /// Gets the projects whose restore uses the version set by the declaration.
    /// </summary>
    public IEnumerable<ProjectNode> GetNodes(
        PackageDeclaration declaration
    ) => _nodes[declaration]
        .Where(x => _reachedPins is null || x.Package.Package.IsReferenced || _reachedPins.Contains((x.Node.Context, declaration)))
        .Select(x => x.Node);

    /// <summary>
    /// Gets the projects that reference the project with the declaration, but set their own version of the package.
    /// </summary>
    public IEnumerable<(ProjectNode Node, RestoredPackage Package)> GetReplacements(PackageDeclaration declaration) => _replacedDeclarations[declaration];

    public void SetReachedPins(IReadOnlySet<(ProjectContext Context, PackageDeclaration Declaration)> reachedPins) => _reachedPins = reachedPins;

    /// <summary>
    /// Gets the target frameworks the declared package must support.
    /// </summary>
    public IReadOnlyCollection<NugetTargetFramework> GetTargetFrameworks(
        PackageDeclaration declaration
    ) => [
        .. _nodes[declaration]
            .Where(x => x.Package.Package.IsReferenced)
            .Select(x => x.Node.Context.TargetFramework)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .Select(x => new NugetTargetFramework(x)),
    ];

    private ProjectNode CreateNode(
        EvaluatedProject project,
        List<(PackageDeclaration Declaration, ProjectNode Node, RestoredPackage Package)> replacedDeclarations
    )
    {
        var packages = project.Packages.Values.ToDictionary(
            x => x.Name,
            x => new RestoredPackage(x, IsInherited: false),
            StringComparer.OrdinalIgnoreCase
        );
        var node = new ProjectNode(project.Context, packages);

        var visitedProjects = new HashSet<string> { project.Context.ProjectPath };
        var references = new Queue<string>(project.ProjectReferences.Select(x => x.ProjectPath));

        while (references.TryDequeue(out var projectPath))
        {
            if (
                !visitedProjects.Add(projectPath)
                || GetNearestTargetFramework(projectPath, project.Context.TargetFramework) is not { } referencedProject
            )
            {
                continue;
            }

            foreach (var original in referencedProject.Packages.Values.Where(x => x.IsReferenced))
            {
                var publicPackages = original.PossiblePackages.Where(x => !x.IsPrivate).ToList();
                if (publicPackages is not [var first, .. var alternatives])
                {
                    continue;
                }

                var package = first with { Alternatives = alternatives };
                if (!packages.TryGetValue(package.Name, out var restoredPackage))
                {
                    packages.Add(package.Name, new RestoredPackage(package, IsInherited: true));
                }
                else if (restoredPackage.IsInherited)
                {
                    packages[package.Name] = restoredPackage with
                    {
                        Sources = [.. restoredPackage.Sources, package],
                        Package = restoredPackage.Package with
                        {
                            Alternatives = [.. restoredPackage.Package.Alternatives, .. package.PossiblePackages],
                        },
                    };
                }
                else
                {
                    if (!restoredPackage.Package.IsReferenced)
                    {
                        restoredPackage = restoredPackage with { Package = restoredPackage.Package with { IsReferenced = true } };
                        packages[package.Name] = restoredPackage;
                    }

                    replacedDeclarations.AddRange(package.Declarations
                        .Where(declaration => restoredPackage.Package.PossiblePackages.Any(x => x.Declaration != declaration))
                        .Select(x => (x, node, restoredPackage))
                    );
                }
            }

            foreach (var projectReference in referencedProject.ProjectReferences.Where(x => !x.IsPrivate))
            {
                references.Enqueue(projectReference.ProjectPath);
            }
        }

        return node;
    }

    private EvaluatedProject? GetNearestTargetFramework(string projectPath, string targetFramework) => NuGetFrameworkUtility.GetNearest(
        _projects[projectPath],
        TargetFrameworksResolver.Parse(targetFramework),
        x => TargetFrameworksResolver.Parse(x.Context.TargetFramework)
    );
}
