using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using NuGet.Frameworks;
using System;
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
        if (targetFrameworks.Count == 0)
        {
            targetFrameworks = [NugetTargetFramework.Any];
        }

        var nearestDependencySets = new List<DependencySet>(targetFrameworks.Count);

        foreach (var targetFramework in targetFrameworks.AsValueEnumerable().Distinct())
        {
            if (dependencySets.Count == 0 || targetFramework == NugetTargetFramework.Any)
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

    /// <summary>
    /// Selects the dependency groups from the main feed, or from the fallback feed when the main one does not have the package.
    /// </summary>
    public IReadOnlyCollection<DependencySet> GetPreferredDependencySets(
        IEnumerable<KeyValuePair<EPackageSource, IReadOnlyCollection<DependencySet>>> dependencySets,
        IReadOnlyCollection<NugetTargetFramework> targetFrameworks
    ) => dependencySets
        .AsValueEnumerable()
        .OrderBy(x => x.Key switch
        {
            EPackageSource.Default => 0,
            EPackageSource.Fallback => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(x.Key), x.Key, null),
        })
        .Select(x => GetNearestDependencySets(x.Value, targetFrameworks))
        .FirstOrDefault() ?? [];

    private static NuGetFramework Parse(string targetFramework)
    {
        var framework = NuGetFramework.Parse(targetFramework, DefaultFrameworkNameProvider.Instance);

        // The SDK restores net8.0-windows as net8.0-windows7.0
        return framework is { Platform: "windows", PlatformVersion: { Major: 0, Minor: 0 } }
            ? new NuGetFramework(framework.Framework, framework.Version, framework.Platform, new Version(7, 0))
            : framework;
    }
}
