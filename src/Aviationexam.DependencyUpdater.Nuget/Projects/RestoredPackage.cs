using Aviationexam.DependencyUpdater.Common;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// A package version that NuGet uses when it restores a <see cref="ProjectContext"/>.
/// </summary>
/// <param name="Package">The declared package</param>
/// <param name="IsInherited">
/// True when only referenced projects declare the package. NuGet then restores the highest required version.
/// A version declared or pinned by the restored project itself is final, so a higher requirement below it fails the restore.
/// </param>
public sealed record RestoredPackage(
    ProjectPackage Package,
    bool IsInherited
)
{
    public IReadOnlyList<ProjectPackage> Sources { get; init; } = [Package];

    // The highest version of the referenced projects is restored. Each project can select its lowest conditional version.
    public PackageVersion GetVersion(
        Func<ProjectPackage, PackageVersion> version
    ) => Sources.Max(source => source.PossiblePackages.Min(version)!)!;
}
