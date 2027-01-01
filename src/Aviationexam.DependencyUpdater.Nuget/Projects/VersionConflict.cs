using Aviationexam.DependencyUpdater.Common;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Context">The project that could not be restored</param>
/// <param name="Required">The package version required by the update</param>
/// <param name="CurrentVersion">The version the project uses</param>
public sealed record VersionConflict(
    ProjectContext Context,
    Package Required,
    PackageVersion CurrentVersion
);
