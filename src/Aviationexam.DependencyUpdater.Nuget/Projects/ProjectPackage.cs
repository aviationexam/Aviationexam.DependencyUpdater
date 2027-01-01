using Aviationexam.DependencyUpdater.Common;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// A package version that applies to a <see cref="ProjectContext"/>.
/// </summary>
/// <param name="Name">The package name</param>
/// <param name="Version">The declared version</param>
/// <param name="Declaration">Identifies the version attribute when known. Only declarations discovered by the update parsers are editable.</param>
/// <param name="IsReferenced">False for a central version that only pins a transitive dependency</param>
/// <param name="IsPrivate">True when the package does not flow to projects that reference this project</param>
public sealed record ProjectPackage(
    string Name,
    PackageVersion Version,
    PackageDeclaration? Declaration,
    bool IsReferenced,
    bool IsPrivate = false
)
{
    /// <summary>
    /// Versions the project can use instead of this one, because it is unknown which of them applies.
    /// </summary>
    public IReadOnlyList<ProjectPackage> Alternatives { get; init; } = [];

    public IEnumerable<ProjectPackage> PossiblePackages => [this, .. Alternatives];

    /// <summary>
    /// All elements that can set the version.
    /// </summary>
    public IEnumerable<PackageDeclaration> Declarations => PossiblePackages.Select(x => x.Declaration).OfType<PackageDeclaration>();
}
