using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;

internal sealed class InMemoryPackageFeed : IDependencyVersionsFetcher
{
    private readonly Dictionary<string, List<PackageVersionWithDependencySets>> _packages = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="name">The package name</param>
    /// <param name="version">The package version</param>
    /// <param name="groups">Dependency groups written as <c>tfm: Package minVersion, Package minVersion</c></param>
    public InMemoryPackageFeed Add(string name, string version, params string[] groups)
    {
        if (!_packages.TryGetValue(name, out var versions))
        {
            versions = [];
            _packages[name] = versions;
        }

        versions.Add(new PackageVersionWithDependencySets(Version(version))
        {
            DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>
            {
                [EPackageSource.Default] = [.. groups.Select(ParseGroup)],
            },
        });

        return this;
    }

    public static PackageVersion Version(string version) => new NuGetVersion(version).MapToPackageVersion();

    public Task<IReadOnlyCollection<PackageVersionWithDependencySets>> FetchDependencyVersionsAsync(
        NugetDependency dependency,
        IReadOnlyCollection<NugetSource> sources,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    ) => Task.FromResult<IReadOnlyCollection<PackageVersionWithDependencySets>>(
        _packages.GetValueOrDefault(dependency.NugetPackage.GetPackageName()) ?? []
    );

    public Task<PackageVersionWithDependencySets?> FetchPackageMetadataAsync(
        Package package,
        IReadOnlyCollection<NugetSource> sources,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    ) => Task.FromResult(
        _packages.GetValueOrDefault(package.Name)?.SingleOrDefault(x => x.CompareTo(package.Version) == 0)
    );

    private static DependencySet ParseGroup(string group)
    {
        var parts = group.Split(':', StringSplitOptions.TrimEntries);

        return new DependencySet(parts[0], [
            .. parts[1]
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Split(' '))
                .Select(x => new PackageDependencyInfo(x[0], x.Length > 1 ? Version(x[1]) : null)),
        ]);
    }
}
