using Aviationexam.DependencyUpdater.Common;
using System.Collections.Generic;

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
)
{
    /// <summary>
    /// Elements that can set the version instead of <see cref="Declaration"/>, because it is unknown which of them applies.
    /// </summary>
    public IReadOnlyCollection<PackageDeclaration> AlternativeDeclarations { get; init; } = [];

    /// <summary>
    /// All elements that can set the version.
    /// </summary>
    public IEnumerable<PackageDeclaration> Declarations => Declaration is null ? AlternativeDeclarations : [Declaration, .. AlternativeDeclarations];
}
