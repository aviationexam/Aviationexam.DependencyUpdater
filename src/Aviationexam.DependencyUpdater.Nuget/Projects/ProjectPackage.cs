using Aviationexam.DependencyUpdater.Common;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// A package version that applies to a <see cref="ProjectContext"/>.
/// </summary>
/// <param name="Name">The package name</param>
/// <param name="Version">The declared version</param>
/// <param name="Declaration">The element that sets the version, or null when the updater cannot change it</param>
/// <param name="IsReferenced">False for a central version that only pins a transitive dependency</param>
public sealed record ProjectPackage(
    string Name,
    PackageVersion Version,
    PackageDeclaration? Declaration,
    bool IsReferenced
);
