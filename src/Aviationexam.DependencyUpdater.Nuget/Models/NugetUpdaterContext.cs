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

    /// <summary>
    /// Every Directory.Packages.props file, and whether it has an import, which can bring in the file from a parent directory.
    /// </summary>
    public IReadOnlyCollection<(string Path, bool HasImport)> CentralPackageFiles { get; init; } = [];
}
