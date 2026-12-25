using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Services;
using NuGet.Frameworks;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Models;

/// <summary>
/// Remembers the dependencies of package versions that were read from the feeds.
/// </summary>
public sealed class PackageCatalog(
    TargetFrameworksResolver targetFrameworksResolver
)
{
    private static readonly NugetTargetFramework _netFramework = new("net481");

    private readonly ConcurrentDictionary<(string PackageName, PackageVersion Version), PackageVersionWithDependencySets?> _packages = [];

    /// <param name="packageName">The package name</param>
    /// <param name="version">The package version</param>
    /// <param name="metadata">The metadata, or null when no feed has the version</param>
    public void Add(string packageName, PackageVersion version, PackageVersionWithDependencySets? metadata) =>
        _packages.TryAdd(CreateKey(packageName, version), metadata);

    public bool TryGet(Package package, out PackageVersionWithDependencySets? metadata) =>
        _packages.TryGetValue(CreateKey(package.Name, package.Version), out metadata);

    /// <summary>
    /// Gets the dependencies NuGet restores with the package. A package that is not in any feed has none.
    /// </summary>
    /// <param name="package">The package</param>
    /// <param name="targetFramework">The target framework of the restored project</param>
    /// <param name="allowNetFrameworkFallback">
    /// Whether a package that supports only .NET Framework is accepted for modern .NET. NuGet restores it with warning NU1701
    /// </param>
    /// <returns>Null when the package does not support the target framework.</returns>
    public IReadOnlyCollection<PackageDependencyInfo>? GetDependencies(
        Package package,
        NugetTargetFramework targetFramework,
        bool allowNetFrameworkFallback
    )
    {
        if (!TryGet(package, out var metadata) || metadata is null)
        {
            return [];
        }

        return GetDependencies(metadata, targetFramework)
               ?? (allowNetFrameworkFallback && !IsNetFramework(targetFramework) ? GetDependencies(metadata, _netFramework) : null);
    }

    private IReadOnlyCollection<PackageDependencyInfo>? GetDependencies(PackageVersionWithDependencySets metadata, NugetTargetFramework targetFramework) =>
        targetFrameworksResolver.GetPreferredDependencySets(metadata.DependencySets, [targetFramework]).SingleOrDefault()?.Packages;

    private static bool IsNetFramework(NugetTargetFramework targetFramework) => string.Equals(
        NuGetFramework.Parse(targetFramework.TargetFramework).Framework, FrameworkConstants.FrameworkIdentifiers.Net, StringComparison.OrdinalIgnoreCase
    );

    private static (string PackageName, PackageVersion Version) CreateKey(string packageName, PackageVersion version) =>
        (packageName.ToUpperInvariant(), new PackageVersion(version));
}
