using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Context">The evaluated project and target framework</param>
/// <param name="Packages">Declared package versions by package name</param>
public sealed record EvaluatedProject(
    ProjectContext Context,
    IReadOnlyDictionary<string, ProjectPackage> Packages
);
