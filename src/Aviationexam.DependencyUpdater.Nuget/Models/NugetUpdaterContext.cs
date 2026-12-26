using Aviationexam.DependencyUpdater.Nuget.Projects;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Models;

public sealed record NugetUpdaterContext(
    IReadOnlyCollection<NugetSource> NugetConfigurations,
    IReadOnlyCollection<NugetDependency> Dependencies
)
{
    public IReadOnlyCollection<EvaluatedProject> Projects { get; init; } = [];
}
