using System;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Helpers;

public static class LegacyTargetFramework
{
    /// <summary>
    /// Maps a TargetFrameworkVersion value, for example v4.7.2, to a target framework.
    /// </summary>
    public static string? Parse(string frameworkVersion)
    {
        if (frameworkVersion.StartsWith('v'))
        {
            frameworkVersion = frameworkVersion[1..];
        }

        if (!Version.TryParse(frameworkVersion, out var parsedVersion))
        {
            return null;
        }

        IReadOnlyCollection<(Version, string)> knownVersions =
        [
            (Version.Parse("4.8.1"), "net481"),
            (Version.Parse("4.8"), "net48"),
            (Version.Parse("4.7.2"), "net472"),
            (Version.Parse("4.7.1"), "net471"),
            (Version.Parse("4.7"), "net47"),
            (Version.Parse("4.6.3"), "net463"),
            (Version.Parse("4.6.2"), "net462"),
            (Version.Parse("4.6.1"), "net461"),
            (Version.Parse("4.6.1"), "net452"),
            (Version.Parse("4.6.1"), "net451"),
            (Version.Parse("4.6.1"), "net45"),
            (Version.Parse("4.6.1"), "net403"),
            (Version.Parse("4.6.1"), "net40"),
            (Version.Parse("4.6.1"), "net35"),
            (Version.Parse("4.6.1"), "net20"),
            (Version.Parse("4.6.1"), "net11"),
        ];

        foreach (var (version, tfm) in knownVersions)
        {
            if (parsedVersion >= version)
            {
                return tfm;
            }
        }

        return null;
    }
}
