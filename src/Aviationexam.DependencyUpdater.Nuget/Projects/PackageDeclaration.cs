using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Identifies the element that declares a package version.
/// </summary>
public sealed record PackageDeclaration(
    string FilePath,
    string PackageName,
    int DeclarationIndex
)
{
    public static PackageDeclaration Create(NugetDependency dependency) => new(
        dependency.NugetFile.RelativePath,
        dependency.NugetPackage.GetPackageName(),
        dependency.DeclarationIndex
    );

    public bool Equals(PackageDeclaration? other) => other is not null
                                                     && FilePath == other.FilePath
                                                     && string.Equals(PackageName, other.PackageName, StringComparison.OrdinalIgnoreCase)
                                                     && DeclarationIndex == other.DeclarationIndex;

    public override int GetHashCode() => HashCode.Combine(
        FilePath,
        StringComparer.OrdinalIgnoreCase.GetHashCode(PackageName),
        DeclarationIndex
    );
}
