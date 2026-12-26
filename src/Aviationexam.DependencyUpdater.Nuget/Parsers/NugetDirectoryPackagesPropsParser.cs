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
        IReadOnlyCollection<NugetTargetFramework> targetFrameworks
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
            .GetPackageDeclarations("PackageVersion")
            .AsValueEnumerable()
            .Select(x => (x.Element, x.PackageName, x.DeclarationIndex, Version: ParseVersion(x.Element, x.PackageName, nugetFile)))
            .Where(x => x.Version is not null)
            .Select(x =>
            {
                var condition = conditionalTargetFrameworkResolver.Resolve(x.Element.GetConditionsIncludingParents(), x.PackageName);

                return new NugetDependency(
                    nugetFile,
                    new NugetPackageVersion(
                        x.PackageName,
                        x.Version!,
                        condition
                    ),
                    string.IsNullOrEmpty(condition) ? targetFrameworks : [new NugetTargetFramework(condition)]
                )
                {
                    DeclarationIndex = x.DeclarationIndex,
                    DeclarationAttributes = x.Element.GetDeclarationAttributes(),
                    DeclarationConditions = x.Element.GetConditionsIncludingParents(),
                };
            })
            .ToList();
    }

    private NuGetVersion? ParseVersion(XElement element, string packageName, NugetFile nugetFile)
    {
        var versionValue = element.Attribute("Version")?.Value;
        if (NuGetVersion.TryParse(versionValue, out var version))
        {
            return version;
        }

        if (versionValue is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning("Version '{Version}' of package {PackageName} in {Path} cannot be updated", versionValue, packageName, nugetFile.RelativePath);
        }

        return null;
    }
}
