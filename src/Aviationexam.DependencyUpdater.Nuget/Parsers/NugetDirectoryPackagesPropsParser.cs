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
            .GetPackageDeclarations("PackageVersion")
            .AsValueEnumerable()
            .Where(x => x.Element.Attribute("Version") is not null)
            .Select(x =>
            {
                var condition = conditionalTargetFrameworkResolver.Resolve(x.Element.GetConditionsIncludingParents(), x.PackageName);

                return new NugetDependency(
                    nugetFile,
                    new NugetPackageVersion(
                        x.PackageName,
                        new NuGetVersion(x.Element.Attribute("Version")!.Value),
                        condition
                    ),
                    GetEffectiveTargetFrameworks(
                        condition,
                        x.PackageName,
                        packagesTargetFrameworks,
                        unreferencedTargetFrameworks
                    )
                )
                {
                    DeclarationIndex = x.DeclarationIndex,
                    DeclarationConditions = x.Element.GetConditionsIncludingParents(),
                };
            })
            .ToList();
    }

    public bool HasImport(string repositoryPath, NugetFile nugetFile)
    {
        using var stream = fileSystem.FileOpen(nugetFile.GetFullPath(repositoryPath), FileMode.Open, FileAccess.Read, FileShare.Read);

        return XDocument.Load(stream).Descendants().AsValueEnumerable().Any(x => x.Name.LocalName == "Import");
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
