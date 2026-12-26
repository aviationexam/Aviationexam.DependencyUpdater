namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// A package version that NuGet uses when it restores a <see cref="ProjectContext"/>.
/// </summary>
/// <param name="Package">The declared package</param>
/// <param name="Depth">
/// Distance from the restored project. NuGet prefers the nearest version, so a package can raise only the versions
/// that are farther than its own dependencies. A pinned version has no distance, because it always wins.
/// </param>
public sealed record RestoredPackage(
    ProjectPackage Package,
    int? Depth
);
