using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Microsoft.Extensions.Logging;
using System;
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

        var csprojDependencies = nugetFinder.GetAllCsprojFiles(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => nugetCsprojParser.Parse(repositoryConfig.RepositoryPath, x))
            .ToList();

        var dotnetToolsDependencies = nugetFinder.GetDotnetTools(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => dotnetToolsParser.Parse(repositoryConfig.RepositoryPath, x, defaultTargetFrameworks))
            .ToList();

        var packagesTargetFrameworks = csprojDependencies
            .AsValueEnumerable()
            .GroupBy(x => x.NugetPackage.GetPackageName())
            .ToDictionary(
                x => x.Key,
                IReadOnlyCollection<NugetTargetFramework> (x) => x.AsValueEnumerable().SelectMany(y => y.TargetFrameworks).Distinct().ToList()
            );

        var projectEvaluator = new ProjectEvaluator(fileSystem, projectEvaluatorLogger, repositoryConfig.RepositoryPath);
        var projects = nugetFinder.GetAllCsprojFiles(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => projectEvaluator.Evaluate(x.RelativePath, defaultTargetFrameworks))
            .ToList();
        var declarationTargetFrameworks = GetDeclarationTargetFrameworks(projects);

        var dependencies = nugetFinder.GetDirectoryPackagesPropsFiles(repositoryConfig)
            .AsValueEnumerable()
            .SelectMany(x => nugetDirectoryPackagesPropsParser.Parse(repositoryConfig.RepositoryPath, x, packagesTargetFrameworks, [NugetTargetFramework.Any]))
            .Concat(csprojDependencies.AsValueEnumerable().Where(x => x.NugetPackage is NugetPackageReference { VersionRange: not null }))
            .Select(x => x with { TargetFrameworks = declarationTargetFrameworks.GetValueOrDefault(PackageDeclaration.Create(x)) ?? x.TargetFrameworks })
            .Select(x => x.TargetFrameworks.Count == 0 ? x with { TargetFrameworks = defaultTargetFrameworks } : x)
            .Distinct()
            .Concat(dotnetToolsDependencies)
            .ToList();

        return new NugetUpdaterContext(
            nugetConfigurations,
            dependencies
        )
        {
            Projects = projects,
        };
    }

    /// <summary>
    /// Gets the target frameworks in which projects reference the version set by each declaration.
    /// </summary>
    private static IReadOnlyDictionary<PackageDeclaration, IReadOnlyCollection<NugetTargetFramework>> GetDeclarationTargetFrameworks(
        IReadOnlyCollection<EvaluatedProject> projects
    ) => projects
        .SelectMany(x => x.Packages.Values
            .Where(package => package is { IsReferenced: true, Declaration: not null })
            .Select(package => (Declaration: package.Declaration!, x.Context.TargetFramework))
        )
        .GroupBy(x => x.Declaration, x => x.TargetFramework)
        .ToDictionary(
            x => x.Key,
            IReadOnlyCollection<NugetTargetFramework> (x) => [.. x.Distinct().Order(StringComparer.Ordinal).Select(targetFramework => new NugetTargetFramework(targetFramework))]
        );
}
