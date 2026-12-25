using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Aviationexam.DependencyUpdater.Nuget.Extensions;

public static class FrameworkVersionsExtensions
{
    /// <summary>
    /// Gets the version declared for the target framework, or the version that applies to every target framework.
    /// </summary>
    public static bool TryGetVersion(
        this IDictionary<string, PackageVersion> frameworkVersions,
        string targetFramework,
        [NotNullWhen(true)] out PackageVersion? version
    ) => frameworkVersions.TryGetValue(targetFramework, out version)
         || frameworkVersions.TryGetValue(NugetTargetFramework.Any.TargetFramework, out version);
}
