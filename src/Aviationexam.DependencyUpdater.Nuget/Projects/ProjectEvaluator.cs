using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Microsoft.Extensions.Logging;
using NuGet.Frameworks;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Reads which package versions apply to each target framework of a project.
/// It evaluates the project, its explicit imports, and the nearest <c>Directory.Build.props</c>,
/// <c>Directory.Packages.props</c>, and <c>Directory.Build.targets</c>. SDK files are not evaluated.
/// </summary>
public sealed partial class ProjectEvaluator(
    IFileSystem fileSystem,
    ILogger<ProjectEvaluator> logger,
    string repositoryPath
)
{
    private const string TargetFrameworkProperty = "TargetFramework";
    private const string ConfigurationReference = "$(Configuration)";

    private readonly string _repositoryPath = Path.GetFullPath(repositoryPath);
    private readonly Dictionary<string, XDocument> _documents = [];
    private readonly Dictionary<XElement, PackageDeclaration> _declarations = [];
    private readonly HashSet<string> _reportedExpressions = [];
    private HashSet<string>? _assignedProperties;

    [GeneratedRegex(
        @"\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*'?(?<name>(\$\(\w+\)|[^',()])+?)'?\s*(,\s*'?(?<directory>(\$\(\w+\)|[^'(),])*)'?\s*)?\)\)",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100
    )]
    private static partial Regex GetPathOfFileAboveRegex();

    [GeneratedRegex(
        @"\$\(\[MSBuild\]::GetDirectoryNameOfFileAbove\(\s*'?(?<directory>(\$\(\w+\)|[^'(),])*)'?\s*,\s*'?(?<name>(\$\(\w+\)|[^',()])+?)'?\s*\)\)",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100
    )]
    private static partial Regex GetDirectoryNameOfFileAboveRegex();

    public IReadOnlyCollection<EvaluatedProject> Evaluate(
        string projectPath,
        IReadOnlyCollection<NugetTargetFramework> defaultTargetFrameworks
    )
    {
        IReadOnlyCollection<string> targetFrameworks =
        [
            .. GetTargetFrameworks(EvaluateElements(projectPath, targetFramework: null, countsUnknownAsTrue: false).Properties)
                .Union(GetTargetFrameworks(EvaluateElements(projectPath, targetFramework: null, countsUnknownAsTrue: true).Properties), StringComparer.OrdinalIgnoreCase),
        ];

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

    /// <summary>
    /// Evaluates the project as if the unknown properties were empty, and again with each condition that cannot be evaluated counted as true.
    /// A package keeps each version found.
    /// </summary>
    private EvaluatedProject EvaluateTargetFramework(ProjectContext context)
    {
        var packages = new[] { false, true }
            .SelectMany(countsUnknownAsTrue => EvaluateTargetFramework(context, countsUnknownAsTrue).Packages.Values)
            .SelectMany(x => x.PossiblePackages)
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Select(package => package with { Alternatives = [] }).Distinct().OrderByDescending(package => package.IsReferenced).ToList())
            .ToDictionary(x => x[0].Name, x => x[0] with { Alternatives = x[1..] }, StringComparer.OrdinalIgnoreCase);

        return new EvaluatedProject(context, packages);
    }

    private EvaluatedProject EvaluateTargetFramework(ProjectContext context, bool countsUnknownAsTrue)
    {
        var (properties, items) = EvaluateElements(context.ProjectPath, context.TargetFramework, countsUnknownAsTrue);

        var references = new Dictionary<string, IReadOnlyList<PackageItem>>(StringComparer.OrdinalIgnoreCase);
        var centralVersions = new Dictionary<string, IReadOnlyList<PackageItem>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            SetCurrentFile(properties, item.FilePath);

            switch (item.Element.Name.LocalName)
            {
                case "PackageReference" or "GlobalPackageReference":
                    ApplyPackageItem(references, item, properties);
                    break;
                case "PackageVersion":
                    ApplyPackageItem(centralVersions, item, properties);
                    break;
            }
        }

        if (!IsTrue(properties, "ManagePackageVersionsCentrally"))
        {
            centralVersions.Clear();
        }

        var packages = new Dictionary<string, ProjectPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, possibleReferences) in references)
        {
            AddPackage(possibleReferences
                .SelectMany(reference => reference.Version is null ? centralVersions.GetValueOrDefault(name, []) : [reference])
                .Where(x => x.Version is not null)
                .Select(x => new ProjectPackage(name, x.Version!, x.Declaration, IsReferenced: true))
            );
        }

        if (IsTrue(properties, "CentralPackageTransitivePinningEnabled"))
        {
            foreach (var (name, possibleVersions) in centralVersions)
            {
                AddPackage(possibleVersions
                    .Where(x => x.Version is not null)
                    .Select(x => new ProjectPackage(name, x.Version!, x.Declaration, IsReferenced: false))
                );
            }
        }

        return new EvaluatedProject(context, packages);

        void AddPackage(IEnumerable<ProjectPackage> possiblePackages)
        {
            if (possiblePackages.Distinct().ToList() is [var package, .. var alternatives])
            {
                packages.TryAdd(package.Name, package with { Alternatives = alternatives });
            }
        }
    }

    /// <param name="items">The items of each package that can apply. Only the last one can be certain.</param>
    /// <param name="item">The item to apply</param>
    /// <param name="properties">The property values</param>
    private void ApplyPackageItem(
        Dictionary<string, IReadOnlyList<PackageItem>> items,
        EvaluatedItem item,
        IReadOnlyDictionary<string, string> properties
    )
    {
        var versionOverride = item.Element.Name.LocalName == "PackageReference" ? GetMetadata(item, "VersionOverride", properties) : null;
        var metadata = versionOverride ?? GetMetadata(item, "Version", properties);
        var isCertain = item.IsCertain && metadata is not { IsCertain: false };
        var packageItem = new PackageItem(
            ParseVersion(metadata?.Value, item.FilePath),
            metadata is { IsAttribute: true } ? _declarations.GetValueOrDefault(item.Element) : null,
            isCertain,
            versionOverride is not null
        );

        foreach (var includedName in GetItemNames(item, "Include", properties))
        {
            var possibleItems = items.GetValueOrDefault(includedName, []);

            // NuGet uses the first item when a package is included twice, so a later one matters only when the earlier ones may not apply
            if (!possibleItems.Any(x => x.IsCertain))
            {
                items[includedName] = [.. possibleItems, packageItem];
            }
        }

        foreach (var updatedName in GetItemNames(item, "Update", properties))
        {
            if (packageItem.Version is not null && items.TryGetValue(updatedName, out var possibleItems))
            {
                if (!isCertain)
                {
                    if (packageItem.HasVersionOverride || possibleItems.Any(x => !x.HasVersionOverride))
                    {
                        items[updatedName] = [.. possibleItems, packageItem];
                    }

                    continue;
                }

                items[updatedName] =
                [
                    .. possibleItems.Select(x => x.HasVersionOverride && !packageItem.HasVersionOverride
                        ? x
                        : packageItem with { IsCertain = x.IsCertain }),
                ];
            }
        }

        foreach (var removedName in GetItemNames(item, "Remove", properties))
        {
            items.Remove(removedName);
        }
    }

    private PackageVersion? ParseVersion(string? value, string filePath)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (VersionRange.TryParse(value, out var versionRange))
        {
            return versionRange.MinVersion?.MapToPackageVersion();
        }

        ReportUnsupported(value, filePath);

        return null;
    }

    private static bool IsSupportedItem(
        XElement element
    ) => element.Name.LocalName is "PackageReference" or "GlobalPackageReference" or "PackageVersion";

    private static IReadOnlyCollection<string> GetItemNames(
        EvaluatedItem item,
        string attributeName,
        IReadOnlyDictionary<string, string> properties
    ) => [
        .. MsBuildExpression.Expand(item.Element.Attribute(attributeName)?.Value ?? string.Empty, properties)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    ];

    /// <summary>
    /// Gets the metadata from the attribute or from the last child element that applies.
    /// </summary>
    private (string Value, bool IsAttribute, bool IsCertain)? GetMetadata(EvaluatedItem item, string name, IReadOnlyDictionary<string, string> properties)
    {
        var (child, applies) = item.Element.Elements()
            .Where(x => x.Name.LocalName == name)
            .Select(x => (Element: x, Applies: EvaluateCondition(x, item.FilePath, properties, item.CountsUnknownAsTrue)))
            .LastOrDefault(x => x.Applies ?? item.CountsUnknownAsTrue);
        var value = child?.Value ?? item.Element.Attribute(name)?.Value;

        return value is null ? null : (MsBuildExpression.Expand(value, properties).Trim(), child is null, child is null || applies is true);
    }

    private static bool IsTrue(
        IReadOnlyDictionary<string, string> properties,
        string name
    ) => string.Equals(properties.GetValueOrDefault(name), "true", StringComparison.OrdinalIgnoreCase);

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
    private (Dictionary<string, string> Properties, IReadOnlyCollection<EvaluatedItem> Items) EvaluateElements(
        string projectPath,
        string? targetFramework,
        bool countsUnknownAsTrue
    )
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildProjectName"] = Path.GetFileNameWithoutExtension(projectPath),
            ["MSBuildProjectDirectory"] = Path.GetDirectoryName(GetFullPath(projectPath))!,
            ["Configuration"] = "Debug",
            ["Platform"] = "AnyCPU",
        };

        if (targetFramework is not null)
        {
            properties[TargetFrameworkProperty] = targetFramework;
        }

        // Properties that can have another value in MSBuild
        var uncertainProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectDirectory = Path.GetDirectoryName(projectPath) ?? string.Empty;
        var itemGroups = new List<(XElement ItemGroup, string FilePath, bool IsCertain)>();
        var visitedFiles = new HashSet<string>();

        EvaluateFile(FindFileAbove(projectDirectory, "Directory.Build.props"));
        EvaluateFile(FindDirectoryPackagesProps());
        EvaluateFile(projectPath);
        SetFrameworkProperties();
        EvaluateFile(FindFileAbove(projectDirectory, "Directory.Build.targets"));

        return (properties, [.. itemGroups.SelectMany(x => GetItems(x.ItemGroup, x.FilePath, x.IsCertain))]);

        // The SDK sets them after the project file and before Directory.Build.targets
        void SetFrameworkProperties()
        {
            if (targetFramework is not null && NuGetFramework.Parse(targetFramework) is { IsSpecificFramework: true } framework)
            {
                properties["TargetFrameworkIdentifier"] = framework.Framework;
                properties["TargetFrameworkVersion"] = $"v{framework.Version.ToString(framework.Version.Build > 0 ? 3 : 2)}";
            }
        }

        string? FindDirectoryPackagesProps()
        {
            if (string.Equals(properties.GetValueOrDefault("ImportDirectoryPackagesProps"), "false", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return properties.GetValueOrDefault("DirectoryPackagesPropsPath") is { Length: > 0 } configuredPath
                ? GetRepositoryPath(configuredPath, projectDirectory)
                : FindFileAbove(projectDirectory, "Directory.Packages.props");
        }

        void EvaluateFile(string? filePath, bool isCertain = true)
        {
            if (filePath is not null && visitedFiles.Add(filePath) && LoadDocument(filePath)?.Root is { } root)
            {
                EvaluateContainer(root, filePath, isCertain);
            }
        }

        // A part of the project under an unsupported condition is read, because it can contain packages of the project
        void EvaluateContainer(XElement container, string filePath, bool isCertain)
        {
            foreach (var element in container.Elements())
            {
                SetCurrentFile(properties, filePath);

                switch (element.Name.LocalName)
                {
                    case "PropertyGroup" when AppliesToPackages(element, filePath) is var groupApplies and not false:
                        var groupResult = EvaluateCondition(element, filePath, properties, countsUnknownAsTrue);
                        foreach (var property in element.Elements())
                        {
                            if (
                                (targetFramework is null || !string.Equals(property.Name.LocalName, TargetFrameworkProperty, StringComparison.OrdinalIgnoreCase))
                                && AppliesToPackages(property, filePath) is var propertyApplies and not false
                            )
                            {
                                SetProperty(
                                    property,
                                    filePath,
                                    applies: groupResult & EvaluateCondition(property, filePath, properties, countsUnknownAsTrue),
                                    isCertain,
                                    canDiffer: !isCertain || groupApplies is null || propertyApplies is null
                                );
                            }
                        }

                        break;
                    case "ItemGroup":
                        itemGroups.Add((element, filePath, isCertain));
                        break;
                    case "ImportGroup" when AppliesToPackages(element, filePath) is var applies and not false:
                        EvaluateContainer(element, filePath, isCertain && applies is true);
                        break;
                    case "Import" when element.Attribute("Sdk") is null && AppliesToPackages(element, filePath) is var applies and not false:
                        EvaluateFile(ResolveImport(element, filePath), isCertain && applies is true);
                        break;
                    case "Choose":
                        var isBranchCertain = isCertain;
                        foreach (var branch in element.Elements())
                        {
                            var branchApplies = AppliesToPackages(branch, filePath);
                            if (branchApplies is false)
                            {
                                continue;
                            }

                            isBranchCertain = isBranchCertain && branchApplies is true;
                            EvaluateContainer(branch, filePath, isBranchCertain);

                            // After an unsupported condition, the next branch can be the right one
                            if (branchApplies is true)
                            {
                                break;
                            }
                        }

                        break;
                }
            }
        }

        void SetProperty(XElement property, string filePath, bool? applies, bool isCertain, bool canDiffer)
        {
            var name = property.Name.LocalName;
            var value = Expand(property.Value.Trim(), filePath, properties);
            var hasSameValue = properties.TryGetValue(name, out var currentValue) && currentValue == value;

            if (canDiffer && !hasSameValue || DependsOnUncertainProperty(property.Value) || property.Value.Contains(ConfigurationReference, StringComparison.OrdinalIgnoreCase))
            {
                uncertainProperties.Add(name);
            }
            else if (!canDiffer)
            {
                uncertainProperties.Remove(name);
            }

            var isUsed = applies ?? countsUnknownAsTrue;
            if (countsUnknownAsTrue && isUsed && (applies is null || !isCertain) && name.ToUpperInvariant() is "TARGETFRAMEWORK" or "TARGETFRAMEWORKS")
            {
                // The project can use the existing target frameworks too
                properties[name] = string.Join(';', GetTargetFrameworks(properties).Append(value));
            }
            else if (isUsed && isCertain)
            {
                properties[name] = value;
            }
            else if (isUsed)
            {
                properties.TryAdd(name, value);
            }
        }

        // The result is null when it is unknown, or when it depends on the configuration
        bool? AppliesToPackages(XElement element, string filePath) => element.GetCondition() is { } condition && DependsOnUncertainProperty(condition)
            ? null
            : EvaluateItemCondition(element, filePath, properties, countsUnknownAsTrue);

        bool DependsOnUncertainProperty(string expression) => uncertainProperties.Any(x =>
            expression.Contains($"$({x})", StringComparison.OrdinalIgnoreCase) || expression.Contains($"$({x}.", StringComparison.OrdinalIgnoreCase)
        );

        // An unsupported condition keeps the package: an extra package blocks an update, a missing one lets a wrong update through
        IEnumerable<EvaluatedItem> GetItems(XElement itemGroup, string filePath, bool isCertain)
        {
            SetCurrentFile(properties, filePath);

            var elements = itemGroup.Elements().Where(IsSupportedItem).ToList();
            var groupApplies = elements.Count == 0 ? false : AppliesToPackages(itemGroup, filePath);
            if (groupApplies is false)
            {
                return [];
            }

            var isGroupCertain = isCertain && groupApplies is true;

            return
            [
                .. elements
                    .Select(x => (Element: x, Applies: AppliesToPackages(x, filePath)))
                    .Where(x => x.Applies is true && isGroupCertain ||
                        x.Applies is not false && (x.Element.Attribute("Include") is not null || x.Element.Attribute("Update") is not null))
                    .Select(x => new EvaluatedItem(x.Element, filePath, x.Applies is true && isGroupCertain, countsUnknownAsTrue)),
            ];
        }

        string? ResolveImport(XElement import, string filePath)
        {
            var project = import.Attribute("Project")?.Value ?? string.Empty;
            var importedPath = GetRepositoryPath(Expand(project, filePath, properties), Path.GetDirectoryName(filePath)!);

            if (importedPath is null || !fileSystem.Exists(GetFullPath(importedPath)))
            {
                ReportUnsupported(project, filePath);
                return null;
            }

            return importedPath;
        }
    }

    private void SetCurrentFile(Dictionary<string, string> properties, string filePath)
    {
        properties["MSBuildThisFile"] = Path.GetFileName(filePath);
        properties["MSBuildThisFileDirectory"] = $"{Path.GetDirectoryName(GetFullPath(filePath))}{Path.DirectorySeparatorChar}";
    }

    /// <summary>
    /// Evaluates a condition that decides about packages. A package used only in one configuration is still a package of the project.
    /// </summary>
    /// <returns>Null when the condition is unsupported, or when its result depends on the configuration or on an unknown property.</returns>
    private bool? EvaluateItemCondition(XElement element, string filePath, IReadOnlyDictionary<string, string> properties, bool findsUnknownProperties)
    {
        var result = EvaluateCondition(element, filePath, properties, findsUnknownProperties);

        if (element.GetCondition()?.Contains(ConfigurationReference, StringComparison.OrdinalIgnoreCase) is not true)
        {
            return result;
        }

        var releaseProperties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release",
        };

        return EvaluateCondition(element, filePath, releaseProperties, findsUnknownProperties) == result ? result : null;
    }

    /// <param name="element">The element with the condition</param>
    /// <param name="filePath">The file that contains the element</param>
    /// <param name="properties">The property values</param>
    /// <param name="findsUnknownProperties">False to read an unknown property as empty</param>
    private bool? EvaluateCondition(XElement element, string filePath, IReadOnlyDictionary<string, string> properties, bool findsUnknownProperties)
    {
        if (element.GetCondition() is not { } condition)
        {
            return true;
        }

        var result = MsBuildExpression.EvaluateCondition(
            ExpandFileSearches(condition, filePath, properties),
            properties,
            path => GetRepositoryPath(path, Path.GetDirectoryName(filePath)!) is { } repositoryPath
                    && (fileSystem.Exists(GetFullPath(repositoryPath)) || fileSystem.DirectoryExists(GetFullPath(repositoryPath))),
            name => findsUnknownProperties && IsUnknownProperty(name)
        );

        if (result is null)
        {
            ReportUnsupported(condition, filePath);
        }

        return result;
    }

    /// <summary>
    /// Checks whether nothing in the repository sets the property, so its value can come from the SDK, the environment or the command line.
    /// </summary>
    private bool IsUnknownProperty(string name)
    {
        _assignedProperties ??= FindAssignedProperties();

        return !_assignedProperties.Contains(name);
    }

    private HashSet<string> FindAssignedProperties()
    {
        // The evaluator sets them from the target framework
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TargetFrameworkProperty, "TargetFrameworkIdentifier", "TargetFrameworkVersion" };

        foreach (var pattern in new[] { "*.csproj", "*.props", "*.targets" })
        {
            foreach (var file in fileSystem.EnumerateFiles(_repositoryPath, pattern, NugetFinder.EnumerateFilesOptions))
            {
                var properties = LoadDocument(Path.GetRelativePath(_repositoryPath, file))?.Descendants().Where(x => x.Parent?.Name.LocalName == "PropertyGroup");
                names.UnionWith(properties?.Select(x => x.Name.LocalName) ?? []);
            }
        }

        return names;
    }

    private string Expand(
        string value, string filePath, IReadOnlyDictionary<string, string> properties
    ) => MsBuildExpression.Expand(ExpandFileSearches(value, filePath, properties), properties);

    private string ExpandFileSearches(string value, string filePath, IReadOnlyDictionary<string, string> properties)
    {
        value = GetPathOfFileAboveRegex().Replace(value, x => FindFile(x) is { } path ? GetFullPath(path) : string.Empty);

        return GetDirectoryNameOfFileAboveRegex().Replace(value, x => FindFile(x) is { } path ? Path.GetDirectoryName(GetFullPath(path))! : string.Empty);

        string? FindFile(Match match)
        {
            var currentDirectory = Path.GetDirectoryName(filePath)!;
            var startDirectory = match.Groups["directory"] is { Success: true, Length: > 0 } directory
                ? GetRepositoryPath(MsBuildExpression.Expand(directory.Value, properties), currentDirectory)
                : currentDirectory;

            return startDirectory is null ? null : FindFileAbove(startDirectory, MsBuildExpression.Expand(match.Groups["name"].Value, properties));
        }
    }

    private void ReportUnsupported(string expression, string filePath)
    {
        if (_reportedExpressions.Add(expression) && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning("'{Expression}' in {FilePath} cannot be evaluated", expression, filePath);
        }
    }

    private string GetFullPath(string relativePath) => Path.GetFullPath(relativePath, _repositoryPath);

    /// <returns>The path relative to the repository, or null for a path outside of it.</returns>
    private string? GetRepositoryPath(string path, string baseDirectory)
    {
        path = path.Trim().Replace('\\', Path.DirectorySeparatorChar);
        if (path.Length == 0 || path.Contains("$(", StringComparison.Ordinal))
        {
            return null;
        }

        var relativePath = Path.GetRelativePath(_repositoryPath, Path.GetFullPath(path, GetFullPath(baseDirectory)));

        return relativePath switch
        {
            "." => string.Empty,
            ".." => null,
            _ when Path.IsPathRooted(relativePath) || relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) => null,
            _ => relativePath,
        };
    }

    /// <summary>
    /// Finds the nearest file with the given name, from the given directory up to the repository root.
    /// </summary>
    private string? FindFileAbove(string directory, string fileName)
    {
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            var filePath = Path.Join(current, fileName);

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
        try
        {
            document = XDocument.Load(stream);
        }
        catch (XmlException exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Unable to read {FilePath}", filePath);
            }

            document = new XDocument();
        }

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

    private sealed record EvaluatedItem(
        XElement Element,
        string FilePath,
        bool IsCertain,
        bool CountsUnknownAsTrue
    );

    private sealed record PackageItem(
        PackageVersion? Version,
        PackageDeclaration? Declaration,
        bool IsCertain,
        bool HasVersionOverride
    );
}
