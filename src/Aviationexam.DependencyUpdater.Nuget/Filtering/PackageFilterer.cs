using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Filtering;

public sealed class PackageFilterer
{
    public IEnumerable<NugetUpdateCandidate> FilterPackagesToUpdate(
        DependencyAnalysisResult dependencyAnalysisResult
    )
    {
        foreach (var (dependency, possiblePackageVersions) in dependencyAnalysisResult.DependenciesToUpdate)
        {
            var packageFlags = dependencyAnalysisResult.CandidatePackageFlags is { } candidateFlags
                ? candidateFlags[dependency]
                : dependencyAnalysisResult.PackageFlags;
            var newPossiblePackageVersions = possiblePackageVersions
                .AsValueEnumerable()
                .Where(possiblePackageVersion =>
                    possiblePackageVersion.CompatibleDependencySets.Count > 0
                    && possiblePackageVersion.CompatibleDependencySets.AsValueEnumerable().All(dependencySet =>
                        dependencySet.Packages.AsValueEnumerable().All(package =>
                            package.MinVersion is null
                            || (
                                packageFlags.TryGetValue(new Package(package.Id, package.MinVersion), out var frameworkFlags)
                                && frameworkFlags.TryGetValue(new NugetTargetFramework(dependencySet.TargetFramework), out var flag)
                                && flag is EDependencyFlag.Valid
                            )
                        )
                    )
                )
                .ToList();

            if (newPossiblePackageVersions.Count > 0)
            {
                var possiblePackageVersion = newPossiblePackageVersions
                    .AsValueEnumerable()
                    .OrderByDescending(x => x.PackageVersion)
                    .First();

                yield return new NugetUpdateCandidate(
                    dependency.NugetDependency,
                    possiblePackageVersion
                );
            }
        }
    }
}
