using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using NuGet.Frameworks;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Knows which projects are restored together, for each target framework of each project.
/// </summary>
public sealed class ProjectGraph
{
    private readonly ILookup<string, EvaluatedProject> _projects;
    private readonly ILookup<PackageDeclaration, (EvaluatedProject Project, bool IsReferenced)> _declarations;

    public static ProjectGraph Empty { get; } = new([]);

    public IReadOnlyCollection<EvaluatedProject> Projects { get; }

    public ProjectGraph(IReadOnlyCollection<EvaluatedProject> projects)
    {
        Projects = projects;
        _projects = projects.ToLookup(x => x.Context.ProjectPath);
        _declarations = projects
            .SelectMany(project => GetRestoredPackages(project)
                .Where(x => x.Declaration is not null)
                .Select(x => (Declaration: x.Declaration!, Project: project, IsReferenced: x.IsReferenced && !IsReplaced(project, x)))
            )
            .ToLookup(x => x.Declaration, x => (x.Project, x.IsReferenced));
    }

    /// <summary>
    /// Gets the projects whose restore can use the version set by the declaration.
    /// </summary>
    public IEnumerable<EvaluatedProject> GetProjects(PackageDeclaration declaration) => _declarations[declaration]
        .Select(x => x.Project)
        .Distinct();

    /// <summary>
    /// Gets the target frameworks the declared package must support.
    /// </summary>
    public IReadOnlyCollection<NugetTargetFramework> GetTargetFrameworks(PackageDeclaration declaration) =>
    [
        .. _declarations[declaration]
            .Where(x => x.IsReferenced)
            .Select(x => x.Project.Context.TargetFramework)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .Select(x => new NugetTargetFramework(x)),
    ];

    /// <summary>
    /// The project restores the version from its own declaration, not the one from a referenced project.
    /// </summary>
    private static bool IsReplaced(EvaluatedProject project, ProjectPackage package) =>
        project.Packages.TryGetValue(package.Name, out var ownPackage) && ownPackage.IsReferenced && ownPackage.Declaration != package.Declaration;

    /// <summary>
    /// Gets the packages declared by the project and by the projects it references.
    /// </summary>
    public IEnumerable<ProjectPackage> GetRestoredPackages(EvaluatedProject project) => project.Packages.Values
        .Concat(GetReferencedProjects(project).SelectMany(x => x.Packages.Values.Where(package => package is { IsReferenced: true, IsPrivate: false })));

    /// <summary>
    /// Gets the evaluation of a referenced project that NuGet uses.
    /// NuGet selects it by the target framework of the restored project, even when another project is between them.
    /// </summary>
    public EvaluatedProject? GetReferencedProject(ProjectReference reference, string restoredTargetFramework) => NuGetFrameworkUtility.GetNearest(
        _projects[reference.ProjectPath],
        TargetFrameworksResolver.Parse(restoredTargetFramework),
        x => TargetFrameworksResolver.Parse(x.Context.TargetFramework)
    );

    private IReadOnlyCollection<EvaluatedProject> GetReferencedProjects(EvaluatedProject project)
    {
        var referencedProjects = new Dictionary<string, EvaluatedProject>();
        var references = new Queue<ProjectReference>(project.ProjectReferences);

        while (references.TryDequeue(out var reference))
        {
            if (
                reference.ProjectPath == project.Context.ProjectPath
                || referencedProjects.ContainsKey(reference.ProjectPath)
                || GetReferencedProject(reference, project.Context.TargetFramework) is not { } referencedProject
            )
            {
                continue;
            }

            referencedProjects.Add(reference.ProjectPath, referencedProject);

            foreach (var projectReference in referencedProject.ProjectReferences.Where(x => !x.IsPrivate))
            {
                references.Enqueue(projectReference);
            }
        }

        return referencedProjects.Values;
    }
}
