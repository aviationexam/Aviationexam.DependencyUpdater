using Aviationexam.DependencyUpdater.Common;
using System;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Type">The kind of the problem</param>
/// <param name="Context">The project that cannot be restored</param>
/// <param name="DependentName">The package or project that requires the package</param>
/// <param name="Package">The package version the project uses, or null when the versions are unknown</param>
/// <param name="RequiredVersion">The version required by the dependent, or null when the problem is not about a version</param>
/// <param name="DependentDeclarations">Declarations that bring the dependent into the project, the nearest to the dependent first</param>
/// <param name="PackageDeclarations">Declarations that decide the version of the package, the nearest to the package first</param>
public sealed record RestoreProblem(
    ERestoreProblem Type,
    ProjectContext Context,
    string DependentName,
    Package? Package,
    PackageVersion? RequiredVersion,
    IReadOnlyCollection<PackageDeclaration> DependentDeclarations,
    IReadOnlyCollection<PackageDeclaration> PackageDeclarations
)
{
    /// <summary>
    /// Identifies the same problem before and after an update.
    /// </summary>
    public (ERestoreProblem Type, string DependentName, string? PackageName) Key => (Type, DependentName.ToUpperInvariant(), Package?.Name.ToUpperInvariant());

    public string GetDescription() => Type switch
    {
        ERestoreProblem.VersionTooLow =>
            $"'{DependentName}' requires '{Package?.Name}' version '{RequiredVersion?.GetSerializedVersion()}', but the project uses version '{Package?.Version.GetSerializedVersion()}'",
        ERestoreProblem.VersionTooHigh =>
            $"'{DependentName}' does not support '{Package?.Name}' version '{Package?.Version.GetSerializedVersion()}'",
        ERestoreProblem.UnsupportedTargetFramework =>
            $"'{Package?.Name}' version '{Package?.Version.GetSerializedVersion()}' does not support the target framework",
        ERestoreProblem.UnknownVersions =>
            "The restored package versions cannot be worked out",
        _ => throw new ArgumentOutOfRangeException(nameof(Type), Type, null),
    };
}
