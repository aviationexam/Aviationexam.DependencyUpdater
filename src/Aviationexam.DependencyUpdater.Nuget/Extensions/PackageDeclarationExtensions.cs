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

    public static XAttribute? FindVersionAttribute(
        this XDocument document,
        string elementName,
        NugetDependency dependency
    ) => document.GetPackageDeclarations(elementName)
        .FirstOrDefault(x =>
            string.Equals(x.PackageName, dependency.NugetPackage.GetPackageName(), StringComparison.OrdinalIgnoreCase)
            && x.DeclarationIndex == dependency.DeclarationIndex
        )
        .Element?.Attribute("Version");
}
