using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Context">The evaluated project and target framework</param>
/// <param name="Packages">Declared package versions by package name</param>
/// <param name="ProjectReferences">Projects whose packages are restored together with this project</param>
public sealed record EvaluatedProject(
    ProjectContext Context,
    IReadOnlyDictionary<string, ProjectPackage> Packages,
    IReadOnlyCollection<ProjectReference> ProjectReferences
);
