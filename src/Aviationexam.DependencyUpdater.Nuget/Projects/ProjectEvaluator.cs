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
    private readonly Dictionary<XElement, IReadOnlyCollection<PackageDeclaration>> _declarations = [];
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
        var targetFrameworks = FindTargetFrameworks(EUnknownCondition.PropertyIsEmpty);

        if (targetFrameworks.Count == 0)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning("Unable to determine target frameworks of {ProjectPath}, the configured ones are used", projectPath);
            }

            targetFrameworks = [.. defaultTargetFrameworks.Select(x => x.TargetFramework)];
        }

        return
        [
            .. targetFrameworks
                .Union(FindTargetFrameworks(EUnknownCondition.True), StringComparer.OrdinalIgnoreCase)
                .Union(FindTargetFrameworks(EUnknownCondition.Opposite), StringComparer.OrdinalIgnoreCase)
                .Select(x => EvaluateTargetFramework(new ProjectContext(projectPath, x))),
        ];

        IReadOnlyCollection<string> FindTargetFrameworks(
            EUnknownCondition unknownCondition
        ) => GetTargetFrameworks(EvaluateElements(projectPath, targetFramework: null, unknownCondition).Properties);
    }

    /// <summary>
    /// Evaluates the project once for each way to count a condition that cannot be evaluated.
    /// A package keeps each version found, and a project reference is private only when it is private each time.
    /// </summary>
    private EvaluatedProject EvaluateTargetFramework(ProjectContext context)
    {
        IReadOnlyCollection<EvaluatedProject> projects =
        [
            EvaluateTargetFramework(context, EUnknownCondition.PropertyIsEmpty),
            EvaluateTargetFramework(context, EUnknownCondition.True),
            EvaluateTargetFramework(context, EUnknownCondition.Opposite),
        ];
        var packages = projects
            .SelectMany(x => x.Packages.Values)
            .SelectMany(x => x.PossiblePackages)
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Select(package => package with { Alternatives = [] }).Distinct().OrderByDescending(package => package.IsReferenced).ToList())
            .ToDictionary(x => x[0].Name, x => x[0] with { Alternatives = x[1..] }, StringComparer.OrdinalIgnoreCase);

        var projectReferences = projects
            .SelectMany(x => x.ProjectReferences)
            .GroupBy(x => x.ProjectPath)
            .Select(x => x.First() with { IsPrivate = x.All(reference => reference.IsPrivate) });

        return new EvaluatedProject(context, packages, [.. projectReferences]);
    }

    private EvaluatedProject EvaluateTargetFramework(ProjectContext context, EUnknownCondition unknownCondition)
    {
        var (properties, items) = EvaluateElements(context.ProjectPath, context.TargetFramework, unknownCondition);

        var references = new Dictionary<string, IReadOnlyList<PackageItem>>(StringComparer.OrdinalIgnoreCase);
        var centralVersions = new Dictionary<string, IReadOnlyList<PackageItem>>(StringComparer.OrdinalIgnoreCase);
        var projectReferences = new Dictionary<string, (ProjectReference Reference, bool IsCertain)>();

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
                case "ProjectReference":
                    ApplyProjectReference(projectReferences, item, context.ProjectPath, properties);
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
                .SelectMany(reference => (reference.Version is null ? centralVersions.GetValueOrDefault(name, []) : [reference])
                    .Where(x => x.Version is not null)
                    .Select(x => new ProjectPackage(name, x.Version!, x.Declaration, IsReferenced: true, reference.IsPrivate))
                )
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

        return new EvaluatedProject(context, packages, [.. projectReferences.Values.Select(x => x.Reference).Where(x => !x.IsBuildOnly)]);

        void AddPackage(IEnumerable<ProjectPackage> possiblePackages)
        {
            if (possiblePackages.Distinct().ToList() is [var package, .. var alternatives])
            {
                packages.TryAdd(package.Name, package with { Alternatives = alternatives });
            }
        }
    }

    private void ApplyProjectReference(
        Dictionary<string, (ProjectReference Reference, bool IsCertain)> projectReferences,
        EvaluatedItem item,
        string projectPath,
        IReadOnlyDictionary<string, string> properties
    )
    {
        var referenceOutputAssembly = GetPossibleMetadata(item, "ReferenceOutputAssembly", properties);
        var privateAssets = GetPossibleMetadata(item, "PrivateAssets", properties);

        foreach (var includedPath in GetProjectPaths(item, "Include", projectPath, properties).Except(GetProjectPaths(item, "Exclude", projectPath, properties)))
        {
            if (!fileSystem.Exists(GetFullPath(includedPath)))
            {
                ReportUnsupported(includedPath, projectPath);
                continue;
            }

            var reference = new ProjectReference(
                includedPath,
                IsPrivate(privateAssets, defaultValue: false),
                IsBuildOnly(referenceOutputAssembly, defaultValue: false)
            );

            if (!projectReferences.TryGetValue(includedPath, out var existing) || existing.Reference.IsBuildOnly)
            {
                projectReferences[includedPath] = (reference, item.IsCertain);
            }
            else if (!existing.IsCertain && !reference.IsBuildOnly)
            {
                // NuGet uses the first reference to a project, so a later one matters only when the earlier ones may not apply
                projectReferences[includedPath] = (reference with { IsPrivate = existing.Reference.IsPrivate && reference.IsPrivate }, item.IsCertain);
            }
        }

        foreach (var updatedPath in GetProjectPaths(item, "Update", projectPath, properties))
        {
            if (projectReferences.TryGetValue(updatedPath, out var existing))
            {
                var reference = existing.Reference;
                projectReferences[updatedPath] = existing with
                {
                    Reference = reference with
                    {
                        IsPrivate = (item.IsCertain || reference.IsPrivate) && IsPrivate(privateAssets, reference.IsPrivate),
                        IsBuildOnly = (item.IsCertain || reference.IsBuildOnly) && IsBuildOnly(referenceOutputAssembly, reference.IsBuildOnly),
                    },
                };
            }
        }

        foreach (var removedPath in GetProjectPaths(item, "Remove", projectPath, properties))
        {
            projectReferences.Remove(removedPath);
        }
    }

    /// <summary>
    /// Gets the project files named by an item. Their paths are relative to the project, even when the item comes from an imported file.
    /// </summary>
    private IReadOnlyCollection<string> GetProjectPaths(
        EvaluatedItem item,
        string attributeName,
        string projectPath,
        IReadOnlyDictionary<string, string> properties
    )
    {
        var paths = new List<string>();

        foreach (var itemName in GetItemNames(item, attributeName, properties))
        {
            if (GetRepositoryPath(itemName, Path.GetDirectoryName(projectPath)!) is not { } path)
            {
                ReportUnsupported(itemName, item.FilePath);
            }
            else if (path.Contains('*', StringComparison.Ordinal))
            {
                paths.AddRange(FindProjects(path));
            }
            else
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private IEnumerable<string> FindProjects(string pattern)
    {
        pattern = pattern.Replace(Path.DirectorySeparatorChar, '/');

        var directory = pattern[..(pattern[..pattern.IndexOf('*', StringComparison.Ordinal)].LastIndexOf('/') + 1)];
        var expression = Regex.Escape(pattern)
            .Replace(@"\*\*/", "(.*/)?", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal);

        try
        {
            return
            [
                .. fileSystem
                    .EnumerateFiles(GetFullPath(directory), "*.*proj", new EnumerationOptions { RecurseSubdirectories = true })
                    .Select(x => Path.GetRelativePath(_repositoryPath, x))
                    .Where(x => Regex.IsMatch(
                        x.Replace(Path.DirectorySeparatorChar, '/'), $"^{expression}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)
                    )),
            ];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    // A reference is hidden only when every possible value hides it
    private static bool IsPrivate(
        IReadOnlyCollection<string?> privateAssets,
        bool defaultValue
    ) => privateAssets.All(x => x?.Split(';', StringSplitOptions.TrimEntries).Contains("all", StringComparer.OrdinalIgnoreCase) ?? defaultValue);

    // NuGet does not restore a project that is referenced only for build order
    private static bool IsBuildOnly(
        IReadOnlyCollection<string?> referenceOutputAssembly,
        bool defaultValue
    ) => referenceOutputAssembly.All(x => x?.Equals("false", StringComparison.OrdinalIgnoreCase) ?? defaultValue);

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
        var version = ParseVersion(metadata?.Value, item.FilePath);
        var declarations = metadata is { IsAttribute: true } ? _declarations.GetValueOrDefault(item.Element, []) : [];
        var privateAssets = GetPossibleMetadata(item, "PrivateAssets", properties);
        var packageItem = new PackageItem(
            version,
            Declaration: null,
            IsPrivate(privateAssets, defaultValue: item.Element.Name.LocalName is "GlobalPackageReference"),
            item.IsCertain,
            versionOverride is not null
        );

        foreach (var includedName in GetItemNames(item, "Include", properties))
        {
            var possibleItems = items.GetValueOrDefault(includedName, []);

            // NuGet uses the first item when a package is included twice, so a later one matters only when the earlier ones may not apply
            if (!possibleItems.Any(x => x.IsCertain))
            {
                items[includedName] = [.. possibleItems, packageItem with { Declaration = GetDeclaration(includedName) }];
            }
        }

        foreach (var updatedName in GetItemNames(item, "Update", properties))
        {
            if (items.TryGetValue(updatedName, out var possibleItems))
            {
                items[updatedName] =
                [
                    .. possibleItems.SelectMany(existing =>
                    {
                        var changesVersion = version is not null && (versionOverride is not null || !existing.HasVersionOverride);
                        var updated = existing with
                        {
                            Version = changesVersion ? version : existing.Version,
                            Declaration = changesVersion ? GetDeclaration(updatedName) : existing.Declaration,
                            HasVersionOverride = changesVersion ? versionOverride is not null : existing.HasVersionOverride,
                            IsPrivate = IsPrivate(privateAssets, existing.IsPrivate),
                        };

                        return item.IsCertain || updated == existing
                            ? new[] { updated }
                            : new[] { existing, updated with { IsCertain = false } };
                    }).Distinct(),
                ];
            }
        }

        foreach (var removedName in GetItemNames(item, "Remove", properties))
        {
            items.Remove(removedName);
        }

        PackageDeclaration? GetDeclaration(
            string packageName
        ) => declarations.FirstOrDefault(x => string.Equals(x.PackageName, packageName, StringComparison.OrdinalIgnoreCase));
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
    ) => element.Name.LocalName is "PackageReference" or "GlobalPackageReference" or "PackageVersion" or "ProjectReference";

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
    private (string Value, bool IsAttribute)? GetMetadata(EvaluatedItem item, string name, IReadOnlyDictionary<string, string> properties)
    {
        var child = item.Element.Elements().LastOrDefault(x => x.Name.LocalName == name
            && (EvaluateCondition(x, item.FilePath, properties, item.UnknownCondition) ?? item.UnknownCondition is EUnknownCondition.True)
        );
        var value = child?.Value ?? item.Element.Attribute(name)?.Value;

        return value is null ? null : (MsBuildExpression.Expand(value, properties).Trim(), child is null);
    }

    /// <summary>
    /// Gets the values the metadata can have in any configuration. Null means that the item does not set it.
    /// </summary>
    private IReadOnlyCollection<string?> GetPossibleMetadata(EvaluatedItem item, string name, IReadOnlyDictionary<string, string> properties)
    {
        List<string?> values = [item.Element.Attribute(name)?.Value];

        foreach (var child in item.Element.Elements().Where(x => x.Name.LocalName == name))
        {
            var applies = child.GetCondition() is { } condition && ContainsProperty(condition, item.UncertainProperties)
                ? null
                : EvaluateItemCondition(child, item.FilePath, properties, item.UnknownCondition);
            if (applies is true)
            {
                values.Clear();
            }

            if (applies is not false)
            {
                values.Add(child.Value);
            }
        }

        return values.ConvertAll(x => x switch
        {
            null => null,
            // An uncertain property can also be empty
            _ when ContainsProperty(x, item.UncertainProperties) => string.Empty,
            _ => MsBuildExpression.Expand(x, properties).Trim(),
        });
    }

    private static bool ContainsProperty(
        string expression,
        IReadOnlySet<string> properties
    ) => properties.Any(x =>
        expression.Contains($"$({x})", StringComparison.OrdinalIgnoreCase) || expression.Contains($"$({x}.", StringComparison.OrdinalIgnoreCase)
    );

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
        EUnknownCondition unknownCondition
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

        // Properties whose value comes from an element with a condition that cannot be evaluated
        var possibleValues = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);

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

        void EvaluateFile(string? filePath, XElement? uncertainElement = null)
        {
            if (filePath is not null && visitedFiles.Add(filePath) && LoadDocument(filePath)?.Root is { } root)
            {
                EvaluateContainer(root, filePath, uncertainElement);
            }
        }

        // A part of the project under an unsupported condition is read, because it can contain packages of the project
        // The uncertain element is the nearest one with such a condition
        void EvaluateContainer(XElement container, string filePath, XElement? uncertainElement)
        {
            foreach (var element in container.Elements())
            {
                SetCurrentFile(properties, filePath);

                switch (element.Name.LocalName)
                {
                    case "PropertyGroup" when AppliesToPackages(element, filePath) is var groupApplies and not false:
                        var groupResult = EvaluateCondition(element, filePath, properties, unknownCondition);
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
                                    applies: groupResult & EvaluateCondition(property, filePath, properties, unknownCondition),
                                    uncertainElement: groupResult is null ? element : uncertainElement,
                                    canDiffer: uncertainElement is not null || groupApplies is null || propertyApplies is null
                                );
                            }
                        }

                        break;
                    case "ItemGroup":
                        itemGroups.Add((element, filePath, uncertainElement is null));
                        break;
                    case "ImportGroup" when AppliesToPackages(element, filePath) is var applies and not false:
                        EvaluateContainer(element, filePath, applies is true ? uncertainElement : element);
                        break;
                    case "Import" when element.Attribute("Sdk") is null && AppliesToPackages(element, filePath) is var applies and not false:
                        EvaluateFile(ResolveImport(element, filePath), applies is true ? uncertainElement : element);
                        break;
                    case "Choose":
                        var isBranchCertain = true;
                        foreach (var branch in element.Elements())
                        {
                            var branchApplies = AppliesToPackages(branch, filePath);
                            if (branchApplies is false)
                            {
                                continue;
                            }

                            isBranchCertain = isBranchCertain && branchApplies is true;
                            EvaluateContainer(branch, filePath, isBranchCertain ? uncertainElement : element);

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

        void SetProperty(XElement property, string filePath, bool? applies, XElement? uncertainElement, bool canDiffer)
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

            if (applies is false || applies is null && unknownCondition is not EUnknownCondition.True)
            {
                return;
            }

            if (unknownCondition is EUnknownCondition.True && (applies is null || uncertainElement is not null))
            {
                if (name.ToUpperInvariant() is "TARGETFRAMEWORK" or "TARGETFRAMEWORKS")
                {
                    // The project can use the existing target frameworks too
                    properties[name] = string.Join(';', GetTargetFrameworks(properties).Append(value));
                }
                else if (possibleValues.TryAdd(name, uncertainElement ?? property) || possibleValues[name] == uncertainElement)
                {
                    // Another uncertain element does not replace the value, because the opposite evaluation uses the last one
                    properties[name] = value;
                }
            }
            else if (uncertainElement is null)
            {
                properties[name] = value;
                possibleValues.Remove(name);
            }
            else
            {
                properties.TryAdd(name, value);
            }
        }

        // The result is null when it is unknown, or when it depends on the configuration
        bool? AppliesToPackages(XElement element, string filePath) => element.GetCondition() is { } condition && DependsOnUncertainProperty(condition)
            ? null
            : EvaluateItemCondition(element, filePath, properties, unknownCondition);

        bool DependsOnUncertainProperty(string expression) => ContainsProperty(expression, uncertainProperties);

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
                    .Select(x => new EvaluatedItem(x.Element, filePath, x.Applies is true && isGroupCertain, unknownCondition, uncertainProperties)),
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
    /// <returns>Null when the condition cannot be evaluated, or when its result depends on the configuration.</returns>
    private bool? EvaluateItemCondition(XElement element, string filePath, IReadOnlyDictionary<string, string> properties, EUnknownCondition unknownCondition)
    {
        var result = EvaluateCondition(element, filePath, properties, unknownCondition);

        if (element.GetCondition()?.Contains(ConfigurationReference, StringComparison.OrdinalIgnoreCase) is not true)
        {
            return result;
        }

        var releaseProperties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release",
        };

        return EvaluateCondition(element, filePath, releaseProperties, unknownCondition) == result ? result : null;
    }

    /// <returns>Null when the condition cannot be evaluated. <see cref="EUnknownCondition.Opposite"/> always gives a result.</returns>
    private bool? EvaluateCondition(XElement element, string filePath, IReadOnlyDictionary<string, string> properties, EUnknownCondition unknownCondition)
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
            name => unknownCondition is not EUnknownCondition.PropertyIsEmpty && IsUnknownProperty(name)
        );

        if (result is null)
        {
            ReportUnsupported(condition, filePath);
        }

        return result is null && unknownCondition is EUnknownCondition.Opposite
            ? EvaluateCondition(element, filePath, properties, EUnknownCondition.PropertyIsEmpty) is false
            : result;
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
        // The target framework properties always come from the project, so they are empty when no file sets them
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TargetFrameworkProperty, "TargetFrameworks", "TargetFrameworkIdentifier", "TargetFrameworkVersion" };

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
            foreach (var declarations in document.GetPackageDeclarations(elementName).GroupBy(x => x.Element))
            {
                _declarations[declarations.Key] = [.. declarations.Select(x => new PackageDeclaration(filePath, x.PackageName, x.DeclarationIndex))];
            }
        }

        return document;
    }

    /// <summary>
    /// The ways to count a condition that uses an unknown property or an unsupported function.
    /// </summary>
    private enum EUnknownCondition
    {
        /// <summary>
        /// The unknown property is empty.
        /// </summary>
        PropertyIsEmpty,

        True,

        /// <summary>
        /// The opposite of the result with an empty property, for example false for <c>'$(OS)' != 'Windows_NT'</c>.
        /// </summary>
        Opposite,
    }

    private sealed record EvaluatedItem(
        XElement Element,
        string FilePath,
        bool IsCertain,
        EUnknownCondition UnknownCondition,
        IReadOnlySet<string> UncertainProperties
    );

    private sealed record PackageItem(
        PackageVersion? Version,
        PackageDeclaration? Declaration,
        bool IsPrivate,
        bool IsCertain,
        bool HasVersionOverride
    );
}
