using Aviationexam.DependencyUpdater.Nuget.Models;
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
    private readonly ILookup<PackageDeclaration, ProjectNode> _nodes;

    public static ProjectGraph Empty { get; } = new([]);

    public IReadOnlyCollection<ProjectNode> Nodes { get; }

    public ProjectGraph(IReadOnlyCollection<EvaluatedProject> projects)
    {
        _projects = projects.ToLookup(x => x.Context.ProjectPath);
        Nodes = [.. projects.Select(x => new ProjectNode(x.Context, GetRestoredPackages(x)))];
        _nodes = Nodes
            .SelectMany(node => node.Packages.Values
                .Where(x => x.Package.Declaration is not null)
                .Select(x => (Declaration: x.Package.Declaration!, Node: node))
            )
            .ToLookup(x => x.Declaration, x => x.Node);
    }

    /// <summary>
    /// Gets the projects whose restore uses the version set by the declaration.
    /// </summary>
    public IEnumerable<ProjectNode> GetNodes(PackageDeclaration declaration) => _nodes[declaration];

    /// <summary>
    /// Gets the target frameworks the declared package must support.
    /// </summary>
    public IReadOnlyCollection<NugetTargetFramework> GetTargetFrameworks(PackageDeclaration declaration) =>
    [
        .. GetNodes(declaration)
            .Where(x => x.Packages[declaration.PackageName].Package.IsReferenced)
            .Select(x => x.Context.TargetFramework)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .Select(x => new NugetTargetFramework(x)),
    ];

    private Dictionary<string, RestoredPackage> GetRestoredPackages(EvaluatedProject project)
    {
        var packages = project.Packages.Values.ToDictionary(
            x => x.Name,
            x => new RestoredPackage(x, x.IsReferenced ? 1 : null),
            StringComparer.OrdinalIgnoreCase
        );

        var visitedProjects = new HashSet<string> { project.Context.ProjectPath };
        var references = new Queue<(string ProjectPath, int Depth)>(project.ProjectReferences.Select(x => (x.ProjectPath, 1)));

        while (references.TryDequeue(out var reference))
        {
            if (
                !visitedProjects.Add(reference.ProjectPath)
                || GetNearestTargetFramework(reference.ProjectPath, project.Context.TargetFramework) is not { } referencedProject
            )
            {
                continue;
            }

            var depth = reference.Depth + 1;

            foreach (var package in referencedProject.Packages.Values.Where(x => x is { IsReferenced: true, IsPrivate: false }))
            {
                if (!packages.TryGetValue(package.Name, out var restoredPackage))
                {
                    packages.Add(package.Name, new RestoredPackage(package, depth));
                }
                else if (!restoredPackage.Package.IsReferenced)
                {
                    packages[package.Name] = restoredPackage with { Package = restoredPackage.Package with { IsReferenced = true } };
                }
            }

            foreach (var projectReference in referencedProject.ProjectReferences.Where(x => !x.IsPrivate))
            {
                references.Enqueue((projectReference.ProjectPath, depth));
            }
        }

        return packages;
    }

    private EvaluatedProject? GetNearestTargetFramework(string projectPath, string targetFramework) => NuGetFrameworkUtility.GetNearest(
        _projects[projectPath],
        NuGetFramework.Parse(targetFramework),
        x => NuGetFramework.Parse(x.Context.TargetFramework)
    );
}
