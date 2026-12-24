using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using NuGet.Frameworks;
using System.Collections.Generic;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Services;

public sealed class TargetFrameworksResolver
{
    /// <summary>
    /// Selects the dependency group NuGet restores for each target framework.
    /// The returned sets are keyed by the requested target framework, not by the framework of the package group.
    /// </summary>
    /// <returns>One set per target framework, or an empty collection when the package does not support all of them.</returns>
    public IReadOnlyCollection<DependencySet> GetNearestDependencySets(
        IReadOnlyCollection<DependencySet> dependencySets,
        IReadOnlyCollection<NugetTargetFramework> targetFrameworks
    )
    {
        var nearestDependencySets = new List<DependencySet>(targetFrameworks.Count);

        foreach (var targetFramework in targetFrameworks.AsValueEnumerable().Distinct())
        {
            if (dependencySets.Count == 0)
            {
                nearestDependencySets.Add(new DependencySet(targetFramework.TargetFramework, []));
                continue;
            }

            var nearestDependencySet = NuGetFrameworkUtility.GetNearest(
                dependencySets,
                Parse(targetFramework.TargetFramework),
                x => Parse(x.TargetFramework)
            );

            if (nearestDependencySet is null)
            {
                return [];
            }

            nearestDependencySets.Add(nearestDependencySet with { TargetFramework = targetFramework.TargetFramework });
        }

        return nearestDependencySets;
    }

    private static NuGetFramework Parse(
        string targetFramework
    ) => NuGetFramework.Parse(targetFramework, DefaultFrameworkNameProvider.Instance);
}
