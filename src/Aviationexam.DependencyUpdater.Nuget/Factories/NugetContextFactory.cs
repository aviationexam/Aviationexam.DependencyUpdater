using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Factories;

public sealed class NugetContextFactory(
    NugetFinder nugetFinder,
    NugetConfigParser nugetConfigParser,
    NugetDirectoryPackagesPropsParser nugetDirectoryPackagesPropsParser,
    NugetCsprojParser nugetCsprojParser,
    DotnetToolsParser dotnetToolsParser,
    IFileSystem fileSystem,
    ILogger<ProjectEvaluator> projectEvaluatorLogger
)
{
    public NugetUpdaterContext CreateContext(
        RepositoryConfig repositoryConfig,
        IReadOnlyCollection<NugetTargetFramework> defaultTargetFrameworks
    )
    {
        var nugetConfigurations = nugetFinder.GetNugetConfig(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => nugetConfigParser.Parse(repositoryConfig.RepositoryPath, x))
            .ToList();

        var csprojFiles = nugetFinder.GetAllCsprojFiles(repositoryConfig).AsValueEnumerable().ToList();
        var csprojDependencies = csprojFiles
            .AsValueEnumerable()
            .SelectMany(x => nugetCsprojParser.Parse(repositoryConfig.RepositoryPath, x))
            .ToList();

        var dotnetToolsDependencies = nugetFinder.GetDotnetTools(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => dotnetToolsParser.Parse(repositoryConfig.RepositoryPath, x, defaultTargetFrameworks))
            .ToList();

        var projectGraph = CreateProjectGraph(csprojFiles, repositoryConfig, defaultTargetFrameworks);

        var dependencies = nugetFinder.GetDirectoryPackagesPropsFiles(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => nugetDirectoryPackagesPropsParser.Parse(repositoryConfig.RepositoryPath, x, [NugetTargetFramework.Any]))
            .Concat(csprojDependencies.AsValueEnumerable().Where(x => x.NugetPackage is NugetPackageReference { VersionRange: not null }))
            .Select(x => projectGraph.GetTargetFrameworks(PackageDeclaration.Create(x)) is { Count: > 0 } targetFrameworks ? x with { TargetFrameworks = targetFrameworks } : x)
            .Select(x => x.TargetFrameworks.Count == 0 ? x with { TargetFrameworks = defaultTargetFrameworks } : x)
            // A file imported by several projects is parsed for each of them
            .GroupBy(PackageDeclaration.Create)
            .Select(x => x.First() with { TargetFrameworks = [.. x.SelectMany(dependency => dependency.TargetFrameworks).Distinct()] })
            .Concat(dotnetToolsDependencies)
            .ToList();

        return new NugetUpdaterContext(
            nugetConfigurations,
            dependencies
        )
        {
            ProjectGraph = projectGraph,
        };
    }

    private ProjectGraph CreateProjectGraph(
        IReadOnlyCollection<NugetFile> csprojFiles,
        RepositoryConfig repositoryConfig,
        IReadOnlyCollection<NugetTargetFramework> defaultTargetFrameworks
    )
    {
        var projectEvaluator = new ProjectEvaluator(fileSystem, projectEvaluatorLogger, repositoryConfig.RepositoryPath);
        var projects = new List<EvaluatedProject>();
        var visitedProjects = new HashSet<string>();
        var projectPaths = new Queue<string>(csprojFiles.Select(x => x.RelativePath));

        while (projectPaths.TryDequeue(out var projectPath))
        {
            if (!visitedProjects.Add(projectPath))
            {
                continue;
            }

            foreach (var project in projectEvaluator.Evaluate(projectPath, defaultTargetFrameworks))
            {
                projects.Add(project);

                foreach (var projectReference in project.ProjectReferences)
                {
                    projectPaths.Enqueue(projectReference.ProjectPath);
                }
            }
        }

        return new ProjectGraph(projects);
    }
}
