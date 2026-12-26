using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Context">The restored project and target framework</param>
/// <param name="Packages">Packages declared by the project and by the projects it references, by package name</param>
public sealed record ProjectNode(
    ProjectContext Context,
    IReadOnlyDictionary<string, RestoredPackage> Packages
);
