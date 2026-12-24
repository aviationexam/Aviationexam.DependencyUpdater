using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Reads which package versions apply to each target framework of a project.
/// It evaluates the project, its explicit imports, and the nearest <c>Directory.Build.props</c>,
/// <c>Directory.Packages.props</c>, and <c>Directory.Build.targets</c>. SDK files are not evaluated.
/// </summary>
public sealed partial class ProjectEvaluator(
    IFileSystem fileSystem,
    ILogger logger,
    string repositoryPath
)
{
    private const string TargetFrameworkProperty = "TargetFramework";

    private readonly string _repositoryPath = Path.GetFullPath(repositoryPath);
    private readonly Dictionary<string, XDocument> _documents = [];
    private readonly Dictionary<XElement, PackageDeclaration> _declarations = [];

    [GeneratedRegex(@"^\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*'?(?<name>[^',)]+)'?\s*(,[^)]*(\)[^)]*)?)?\)\)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex GetPathOfFileAboveRegex();

    public IReadOnlyCollection<EvaluatedProject> Evaluate(
        string projectPath,
        IReadOnlyCollection<NugetTargetFramework> defaultTargetFrameworks
    )
    {
        var targetFrameworks = GetTargetFrameworks(EvaluateElements(projectPath, targetFramework: null).Properties);

        if (targetFrameworks.Count == 0)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning("Unable to determine target frameworks of {ProjectPath}, the configured ones are used", projectPath);
            }

            targetFrameworks = [.. defaultTargetFrameworks.Select(x => x.TargetFramework)];
        }

        return [.. targetFrameworks.Select(x => EvaluateTargetFramework(new ProjectContext(projectPath, x)))];
    }

    private EvaluatedProject EvaluateTargetFramework(ProjectContext context)
    {
        var (properties, itemElements) = EvaluateElements(context.ProjectPath, context.TargetFramework);

        var references = new Dictionary<string, PackageItem>(StringComparer.OrdinalIgnoreCase);
        var centralVersions = new Dictionary<string, PackageItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in itemElements)
        {
            switch (element.Name.LocalName)
            {
                case "PackageReference" or "GlobalPackageReference":
                    ApplyPackageItem(references, element, properties);
                    break;
                case "PackageVersion":
                    ApplyPackageItem(centralVersions, element, properties);
                    break;
            }
        }

        if (!IsTrue(properties, "ManagePackageVersionsCentrally"))
        {
            centralVersions.Clear();
        }

        var packages = new Dictionary<string, ProjectPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, reference) in references)
        {
            var versionItem = reference.Version is null ? centralVersions.GetValueOrDefault(name) : reference;
            if (versionItem?.Version is { } version)
            {
                packages[name] = new ProjectPackage(name, version, versionItem.Declaration, IsReferenced: true);
            }
        }

        if (IsTrue(properties, "CentralPackageTransitivePinningEnabled"))
        {
            foreach (var (name, centralVersion) in centralVersions)
            {
                if (centralVersion.Version is { } version)
                {
                    packages.TryAdd(name, new ProjectPackage(name, version, centralVersion.Declaration, IsReferenced: false));
                }
            }
        }

        return new EvaluatedProject(context, packages);
    }

    private void ApplyPackageItem(
        Dictionary<string, PackageItem> items,
        XElement element,
        IReadOnlyDictionary<string, string> properties
    )
    {
        if (element.Attribute("Remove")?.Value is { } removedName)
        {
            items.Remove(removedName);
            return;
        }

        var versionOverride = ParseVersion(GetMetadata(element, "VersionOverride"), properties);
        var version = versionOverride ?? ParseVersion(GetMetadata(element, "Version"), properties);

        if (element.Attribute("Include")?.Value is { Length: > 0 } includedName)
        {
            items[includedName] = new PackageItem(
                version,
                versionOverride is null && element.Attribute("Version") is not null ? _declarations[element] : null
            );
        }
        else if (
            element.Attribute("Update")?.Value is { } updatedName
            && version is not null
            && items.ContainsKey(updatedName)
        )
        {
            items[updatedName] = new PackageItem(version, Declaration: null);
        }
    }

    private PackageVersion? ParseVersion(string? value, IReadOnlyDictionary<string, string> properties)
    {
        if (value is null)
        {
            return null;
        }

        var expandedValue = MsBuildExpression.Expand(value, properties);
        if (VersionRange.TryParse(expandedValue, out var versionRange))
        {
            return versionRange.MinVersion?.MapToPackageVersion();
        }

        if (logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning("Unable to parse package version '{Version}'", value);
        }

        return null;
    }

    private static bool IsSupportedItem(XElement element) =>
        element.Name.LocalName is "PackageReference" or "GlobalPackageReference" or "PackageVersion";

    private static string? GetMetadata(XElement element, string name) => element.Attribute(name)?.Value
                                                                         ?? element.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;

    private static bool IsTrue(IReadOnlyDictionary<string, string> properties, string name) =>
        string.Equals(properties.GetValueOrDefault(name), "true", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyCollection<string> GetTargetFrameworks(IReadOnlyDictionary<string, string> properties)
    {
        var targetFrameworks = properties.GetValueOrDefault("TargetFrameworks") is { Length: > 0 } multipleTargetFrameworks
            ? multipleTargetFrameworks
            : properties.GetValueOrDefault(TargetFrameworkProperty);

        if (string.IsNullOrEmpty(targetFrameworks))
        {
            targetFrameworks = properties.GetValueOrDefault("TargetFrameworkVersion") is { } legacyVersion
                ? LegacyTargetFramework.Parse(legacyVersion)
                : null;
        }

        return
        [
            .. (targetFrameworks ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => !x.Contains("$(", StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// Evaluates all properties first and items second, because an item condition sees the final property values.
    /// </summary>
    private (IReadOnlyDictionary<string, string> Properties, IReadOnlyCollection<XElement> Items) EvaluateElements(
        string projectPath,
        string? targetFramework
    )
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildProjectName"] = Path.GetFileNameWithoutExtension(projectPath),
            ["MSBuildProjectDirectory"] = Path.GetDirectoryName(GetFullPath(projectPath))!,
        };

        if (targetFramework is not null)
        {
            properties[TargetFrameworkProperty] = targetFramework;
        }

        var itemGroups = new List<(XElement ItemGroup, string FilePath)>();
        var visitedFiles = new HashSet<string>();

        foreach (
            var filePath in new[]
            {
                FindFileAbove(projectPath, "Directory.Build.props"),
                FindFileAbove(projectPath, "Directory.Packages.props"),
                projectPath,
                FindFileAbove(projectPath, "Directory.Build.targets"),
            }
        )
        {
            if (filePath is not null)
            {
                EvaluateFile(filePath);
            }
        }

        var items = itemGroups
            .Select(x => (x.ItemGroup, x.FilePath, Elements: x.ItemGroup.Elements().Where(IsSupportedItem).ToList()))
            .Where(x => x.Elements.Count > 0 && AppliesToItems(x.ItemGroup, x.FilePath))
            .SelectMany(x => x.Elements.Where(element => AppliesToItems(element, x.FilePath)))
            .ToList();

        return (properties, items);

        void EvaluateFile(string filePath)
        {
            if (visitedFiles.Add(filePath) && LoadDocument(filePath)?.Root is { } root)
            {
                EvaluateContainer(root, filePath);
            }
        }

        void EvaluateContainer(XElement container, string filePath)
        {
            foreach (var element in container.Elements())
            {
                properties["MSBuildThisFileDirectory"] = $"{Path.GetDirectoryName(GetFullPath(filePath))}{Path.DirectorySeparatorChar}";

                switch (element.Name.LocalName)
                {
                    case "PropertyGroup" when AppliesToProperties(element):
                        foreach (var property in element.Elements().Where(AppliesToProperties))
                        {
                            if (targetFramework is null || !string.Equals(property.Name.LocalName, TargetFrameworkProperty, StringComparison.OrdinalIgnoreCase))
                            {
                                properties[property.Name.LocalName] = MsBuildExpression.Expand(property.Value.Trim(), properties);
                            }
                        }

                        break;
                    case "ItemGroup":
                        itemGroups.Add((element, filePath));
                        break;
                    case "ImportGroup" when AppliesToProperties(element):
                        EvaluateContainer(element, filePath);
                        break;
                    case "Import" when element.Attribute("Sdk") is null && AppliesToProperties(element):
                        if (ResolveImport(element, filePath) is { } importedFile)
                        {
                            EvaluateFile(importedFile);
                        }

                        break;
                    case "Choose":
                        var branch = element.Elements().FirstOrDefault(x => x.Name.LocalName is "Otherwise" || AppliesToProperties(x));
                        if (branch is not null)
                        {
                            EvaluateContainer(branch, filePath);
                        }

                        break;
                }
            }
        }

        bool AppliesToProperties(XElement element) => MsBuildExpression.EvaluateCondition(element.GetCondition(), properties) is true;

        // Keep the items of an unsupported condition: an extra package blocks an update, a missing one lets a wrong update through
        bool AppliesToItems(XElement element, string filePath)
        {
            var condition = element.GetCondition();
            var result = MsBuildExpression.EvaluateCondition(condition, properties);

            if (result is null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning("Unsupported condition '{Condition}' in {FilePath} is treated as true", condition, filePath);
            }

            return result ?? true;
        }

        string? ResolveImport(XElement import, string filePath)
        {
            var project = import.Attribute("Project")?.Value.Trim() ?? string.Empty;

            if (GetPathOfFileAboveRegex().Match(project) is { Success: true } match)
            {
                return Path.GetDirectoryName(filePath) is { Length: > 0 } directory
                    ? FindFileAbove(directory, match.Groups["name"].Value)
                    : null;
            }

            project = MsBuildExpression.Expand(project, properties).Replace('\\', Path.DirectorySeparatorChar);
            if (project.Length == 0 || project.Contains("$(", StringComparison.Ordinal))
            {
                return null;
            }

            var importedPath = Path.GetRelativePath(
                _repositoryPath,
                Path.GetFullPath(project, Path.GetDirectoryName(GetFullPath(filePath))!)
            );

            return fileSystem.Exists(GetFullPath(importedPath)) ? importedPath : null;
        }
    }

    private string GetFullPath(string relativePath) => Path.GetFullPath(relativePath, _repositoryPath);

    /// <summary>
    /// Finds the nearest file with the given name, from the directory of the given path up to the repository root.
    /// </summary>
    private string? FindFileAbove(string relativePath, string fileName)
    {
        var directory = relativePath;

        while (!string.IsNullOrEmpty(directory))
        {
            directory = Path.GetDirectoryName(directory);
            var filePath = Path.Join(directory, fileName);

            if (fileSystem.Exists(GetFullPath(filePath)))
            {
                return filePath;
            }
        }

        return null;
    }

    private XDocument? LoadDocument(string filePath)
    {
        if (_documents.TryGetValue(filePath, out var document))
        {
            return document;
        }

        var fullPath = GetFullPath(filePath);
        if (!fileSystem.Exists(fullPath))
        {
            return null;
        }

        using var stream = fileSystem.FileOpen(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        document = XDocument.Load(stream);
        _documents[filePath] = document;

        foreach (var elementName in new[] { "PackageReference", "GlobalPackageReference", "PackageVersion" })
        {
            foreach (var (element, packageName, declarationIndex) in document.GetPackageDeclarations(elementName))
            {
                _declarations[element] = new PackageDeclaration(filePath, packageName, declarationIndex);
            }
        }

        return document;
    }

    private sealed record PackageItem(
        PackageVersion? Version,
        PackageDeclaration? Declaration
    );
}
