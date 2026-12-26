using NuGet.Frameworks;
using System;

namespace Aviationexam.DependencyUpdater.Nuget.Helpers;

public static class LegacyTargetFramework
{
    /// <summary>
    /// Maps a TargetFrameworkVersion value, for example v4.7.2, to a target framework.
    /// </summary>
    public static string? Parse(
        string frameworkVersion
    ) => Version.TryParse(frameworkVersion.TrimStart('v'), out var version)
        ? new NuGetFramework(FrameworkConstants.FrameworkIdentifiers.Net, version).GetShortFolderName()
        : null;
}
