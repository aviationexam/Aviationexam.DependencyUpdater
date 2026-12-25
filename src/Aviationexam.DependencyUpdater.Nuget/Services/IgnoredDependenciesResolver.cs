using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;
using PackageDependencyInfo = Aviationexam.DependencyUpdater.Common.PackageDependencyInfo;

namespace Aviationexam.DependencyUpdater.Nuget.Services;

public sealed class IgnoredDependenciesResolver
{
    public bool IsDependencyIgnored(
        PackageDependencyInfo packageDependency,
        IgnoreResolver ignoreResolver,
        IReadOnlyDictionary<string, IDictionary<string, PackageVersion>> currentPackageVersionsPerTargetFramework,
        NugetTargetFramework targetFramework
    )
    {
        var proposedVersion = packageDependency.MinVersion;

        if (proposedVersion is null)
        {
            return false;
        }

        // Get the current version for this specific target framework
        var currentVersion = currentPackageVersionsPerTargetFramework.TryGetValue(packageDependency.Id, out var packageVersions)
                             && packageVersions.TryGetVersion(targetFramework.TargetFramework, out var declaredVersion)
            ? declaredVersion
            : proposedVersion;

        if (currentVersion > proposedVersion)
        {
            return false;
        }

        var isIgnored = ignoreResolver.IsIgnored(
            packageDependency.Id,
            currentVersion,
            proposedVersion
        );

        if (isIgnored)
        {
            return true;
        }

        return false;
    }
}
