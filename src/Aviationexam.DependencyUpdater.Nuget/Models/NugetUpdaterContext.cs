using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Models;

public sealed record NugetUpdaterContext(
    IReadOnlyCollection<NugetSource> NugetConfigurations,
    IReadOnlyCollection<NugetDependency> Dependencies
)
{
    /// <summary>
    /// Packages referenced by each project, including references from imported files.
    /// A reference has no version when the version is declared centrally.
    /// </summary>
    public IReadOnlyCollection<(string ProjectPath, NugetDependency Reference)> ProjectReferences { get; init; } = [];
}
