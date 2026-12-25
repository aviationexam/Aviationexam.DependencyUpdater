using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;

internal sealed class InMemoryPackageFeed : IDependencyVersionsFetcher, IEnumerable<Package>
{
    private readonly Dictionary<string, List<PackageVersionWithDependencySets>> _packages = new(StringComparer.OrdinalIgnoreCase);

    public string? UnavailablePackage { get; set; }

    public void Add(Package package, IReadOnlyCollection<DependencySet> dependencySets)
    {
        if (!_packages.TryGetValue(package.Name, out var versions))
        {
            versions = [];
            _packages[package.Name] = versions;
        }

        versions.Add(new PackageVersionWithDependencySets(package.Version)
        {
            DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>
            {
                [EPackageSource.Default] = dependencySets,
            },
        });
    }

    public IEnumerator<Package> GetEnumerator() => _packages
        .SelectMany(x => x.Value.Select(version => new Package(x.Key, new PackageVersion(version))))
        .GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public Task<IReadOnlyCollection<PackageVersionWithDependencySets>> FetchDependencyVersionsAsync(
        NugetDependency dependency,
        IReadOnlyCollection<NugetSource> sources,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    ) => dependency.NugetPackage.GetPackageName() == UnavailablePackage
        ? throw new InvalidOperationException("The feed is not available")
        : Task.FromResult<IReadOnlyCollection<PackageVersionWithDependencySets>>(
            _packages.GetValueOrDefault(dependency.NugetPackage.GetPackageName()) ?? []
        );

    public Task<PackageVersionWithDependencySets?> FetchPackageMetadataAsync(
        Package package,
        IReadOnlyCollection<NugetSource> sources,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        CancellationToken cancellationToken
    ) => package.Name == UnavailablePackage
        ? throw new InvalidOperationException("The feed is not available")
        : Task.FromResult(
            _packages.GetValueOrDefault(package.Name)?.SingleOrDefault(x => x.CompareTo(package.Version) == 0)
        );
}
