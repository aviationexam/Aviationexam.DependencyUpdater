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
    /// </summary>
    public static IEnumerable<(XElement Element, string PackageName, int DeclarationIndex)> GetPackageDeclarations(
        this XDocument document,
        string elementName
    )
    {
        var declarationCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in document.Descendants().Where(x => x.Name.LocalName == elementName))
        {
            if (element.Attribute("Include")?.Value is not { Length: > 0 } packageName)
            {
                continue;
            }

            var declarationIndex = declarationCounts.GetValueOrDefault(packageName);
            declarationCounts[packageName] = declarationIndex + 1;

            yield return (element, packageName, declarationIndex);
        }
    }

    /// <summary>
    /// Finds the version of the declaration the dependency was parsed from.
    /// When a branch has the declarations in a different order, the only one with the same conditions is used.
    /// </summary>
    public static XAttribute? FindVersionAttribute(
        this XDocument document,
        string elementName,
        NugetDependency dependency
    )
    {
        var declarations = document.GetPackageDeclarations(elementName)
            .Where(x => string.Equals(x.PackageName, dependency.NugetPackage.GetPackageName(), StringComparison.OrdinalIgnoreCase))
            .Where(x => dependency.DeclarationConditions is not { } conditions || x.Element.GetConditionsIncludingParents().SequenceEqual(conditions))
            .ToList();

        var element = declarations.FirstOrDefault(x => x.DeclarationIndex == dependency.DeclarationIndex).Element
                      ?? (declarations.Count == 1 ? declarations[0].Element : null);

        return element?.Attribute("Version");
    }
}
