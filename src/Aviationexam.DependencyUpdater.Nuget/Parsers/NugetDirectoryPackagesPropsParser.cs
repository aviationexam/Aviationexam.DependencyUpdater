using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Parsers;

public class NugetDirectoryPackagesPropsParser(
    IFileSystem fileSystem,
    ILogger<NugetDirectoryPackagesPropsParser> logger,
    ConditionalTargetFrameworkResolver conditionalTargetFrameworkResolver
)
{
    public IEnumerable<NugetDependency> Parse(
        string repositoryPath,
        NugetFile nugetFile,
        IReadOnlyDictionary<string, IReadOnlyCollection<NugetTargetFramework>> packagesTargetFrameworks,
        IReadOnlyCollection<NugetTargetFramework> unreferencedTargetFrameworks
    )
    {
        var directoryPackagesPropsFilePath = nugetFile.GetFullPath(repositoryPath);

        // Check if file exists
        if (!fileSystem.Exists(directoryPackagesPropsFilePath))
        {
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError("csproj file not found at {path}", directoryPackagesPropsFilePath);
            }

            return [];
        }

        using var stream = fileSystem.FileOpen(directoryPackagesPropsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var doc = XDocument.Load(stream);

        return doc
            .Descendants()
            .AsValueEnumerable()
            .Where(e => e.Name.LocalName == "PackageVersion")
            .Select(x =>
            {
                var packageName = x.Attribute("Include")?.Value;
                return new
                {
                    Include = packageName,
                    Version = x.Attribute("Version")?.Value,
                    Condition = conditionalTargetFrameworkResolver.Resolve(x.GetConditionsIncludingParents(), packageName),
                };
            })
            .Where(x => x.Include is not null && x.Version is not null)
            .Select(x => new NugetDependency(
                nugetFile,
                new NugetPackageVersion(
                    x.Include!,
                    new NuGetVersion(x.Version!),
                    x.Condition
                ),
                GetEffectiveTargetFrameworks(
                    x.Condition,
                    x.Include!,
                    packagesTargetFrameworks,
                    unreferencedTargetFrameworks
                )
            ))
            .ToList();
    }

    private IReadOnlyCollection<NugetTargetFramework> GetEffectiveTargetFrameworks(
        string? conditionalTargetFramework,
        string packageName,
        IReadOnlyDictionary<string, IReadOnlyCollection<NugetTargetFramework>> packagesTargetFrameworks,
        IReadOnlyCollection<NugetTargetFramework> unreferencedTargetFrameworks
    )
    {
        // If there's a condition, try to extract the target framework
        if (!string.IsNullOrEmpty(conditionalTargetFramework))
        {
            return [new NugetTargetFramework(conditionalTargetFramework)];
        }

        return packagesTargetFrameworks.TryGetValue(packageName, out var packageTargetFrameworks)
            ? packageTargetFrameworks
            : unreferencedTargetFrameworks;
    }
}
