using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Extensions;

public static class PackageDeclarationExtensions
{
    /// <summary>
    /// Gets the elements that declare a package, together with their position among the declarations of the same package.
    /// An element with a list of packages is returned once for each of them.
    /// </summary>
    public static IEnumerable<(XElement Element, string PackageName, int DeclarationIndex)> GetPackageDeclarations(
        this XDocument document,
        string elementName
    )
    {
        var declarationCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in document.Descendants().Where(x => x.Name.LocalName == elementName))
        {
            foreach (var packageName in element.GetPackageNames())
            {
                var declarationIndex = declarationCounts.GetValueOrDefault(packageName);
                declarationCounts[packageName] = declarationIndex + 1;

                yield return (element, packageName, declarationIndex);
            }
        }
    }

    private static XAttribute? GetPackageNamesAttribute(
        this XElement element
    ) => element.Attribute("Include") ?? element.Attribute("Update");

    private static IEnumerable<string> GetPackageNames(
        this XElement element
    ) => (element.GetPackageNamesAttribute()?.Value ?? string.Empty)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase);

    internal static XAttribute? GetVersionAttribute(
        this XElement element
    ) => element.Name.LocalName == "PackageReference" && element.Attribute("VersionOverride") is { } versionOverride
        ? versionOverride
        : element.Attribute("Version");

    internal static (bool IsUpdate, bool IsVersionOverride) GetDeclarationAttributes(
        this XElement element
    ) => (element.Attribute("Update") is not null, element.GetVersionAttribute()?.Name.LocalName == "VersionOverride");

    /// <summary>
    /// Sets the version of the declaration the dependency was parsed from.
    /// When declarations move on a branch, only a unique match on attributes and conditions is safe.
    /// </summary>
    /// <returns>False when the declaration was not found.</returns>
    public static bool TrySetVersion(
        this XDocument document,
        string elementName,
        NugetDependency dependency,
        PackageVersion version
    )
    {
        var declarations = document.GetPackageDeclarations(elementName)
            .Where(x => string.Equals(x.PackageName, dependency.NugetPackage.GetPackageName(), StringComparison.OrdinalIgnoreCase))
            .Where(x => dependency.DeclarationAttributes is not { } attributes || x.Element.GetDeclarationAttributes() == attributes)
            .Where(x => dependency.DeclarationConditions is not { } conditions || x.Element.GetConditionsIncludingParents().SequenceEqual(conditions))
            .ToList();

        var declaration = declarations.FirstOrDefault(x => x.DeclarationIndex == dependency.DeclarationIndex);
        if (declaration.Element is null && declarations.Count == 1)
        {
            declaration = declarations[0];
        }

        if (declaration.Element?.GetVersionAttribute() is not { } versionAttribute)
        {
            return false;
        }

        var versionValue = version.GetSerializedVersion();
        if (versionAttribute.Value != versionValue)
        {
            declaration.Element.SeparatePackage(declaration.PackageName).GetVersionAttribute()!.Value = versionValue;
        }

        return true;
    }

    /// <summary>
    /// Moves the package from a list of packages to its own element, because the other packages may not have the same version.
    /// </summary>
    private static XElement SeparatePackage(this XElement element, string packageName)
    {
        var otherPackageNames = element.GetPackageNames().Where(x => x != packageName).ToList();
        if (otherPackageNames.Count == 0)
        {
            return element;
        }

        var separatedElement = new XElement(element);
        separatedElement.GetPackageNamesAttribute()!.Value = packageName;
        element.GetPackageNamesAttribute()!.Value = string.Join(';', otherPackageNames);

        element.AddBeforeSelf(separatedElement);
        if (separatedElement.PreviousNode is XText { Value: var indentation } && string.IsNullOrWhiteSpace(indentation))
        {
            element.AddBeforeSelf(new XText(indentation[Math.Max(indentation.LastIndexOf('\n'), 0)..]));
        }

        return separatedElement;
    }
}
