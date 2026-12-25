using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Services;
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
    private readonly ConcurrentDictionary<(string PackageName, PackageVersion Version), PackageVersionWithDependencySets?> _packages = [];

    /// <param name="packageName">The package name</param>
    /// <param name="version">The package version</param>
    /// <param name="metadata">The metadata, or null when no feed has the version</param>
    public void Add(string packageName, PackageVersion version, PackageVersionWithDependencySets? metadata) =>
        _packages.TryAdd(CreateKey(packageName, version), metadata);

    public bool Contains(Package package) => _packages.ContainsKey(CreateKey(package.Name, package.Version));

    /// <summary>
    /// Gets the dependencies NuGet restores with the package. A package that is not in any feed has none.
    /// </summary>
    /// <returns>Null when the package does not support the target framework.</returns>
    public IReadOnlyCollection<PackageDependencyInfo>? GetDependencies(Package package, NugetTargetFramework targetFramework) =>
        _packages.GetValueOrDefault(CreateKey(package.Name, package.Version)) is { } metadata
            ? targetFrameworksResolver.GetPreferredDependencySets(metadata.DependencySets, [targetFramework]).SingleOrDefault()?.Packages
            : [];

    private static (string PackageName, PackageVersion Version) CreateKey(string packageName, PackageVersion version) =>
        (packageName.ToUpperInvariant(), new PackageVersion(version));
}
