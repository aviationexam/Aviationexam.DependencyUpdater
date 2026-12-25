using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using System.Linq;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class TargetFrameworksResolverTests
{
    [Theory]
    [InlineData("netstandard2.0;net8.0", "net10.0", "net8.0")]
    [InlineData("netstandard2.0;net8.0", "netstandard2.0", "netstandard2.0")]
    [InlineData("net462;net8.0", "net48;net10.0", "net462;net8.0")]
    [InlineData("netstandard2.0;net10.0", "net9.0;net10.0", "netstandard2.0;net10.0")]
    [InlineData("any", "net10.0", "any")]
    [InlineData("net8.0", "netstandard2.0", "")]
    [InlineData("net8.0", "netstandard2.0;net10.0", "")]
    [InlineData("net462;net6.0-windows7.0", "net9.0-windows", "net6.0-windows7.0")]
    [InlineData("net8.0;net8.0-windows7.0", "net8.0-windows", "net8.0-windows7.0")]
    public void GetNearestDependencySets_SelectsOneGroupPerTargetFramework(
        string packageGroups, string targetFrameworks, string expectedGroups
    )
    {
        // Arrange
        var projectFrameworks = Split(targetFrameworks);
        var dependencySets = Split(packageGroups).Select(x => new DependencySet(x, [new PackageDependencyInfo(x)])).ToList();

        // Act
        var result = new TargetFrameworksResolver().GetNearestDependencySets(
            dependencySets,
            [.. projectFrameworks.Select(x => new NugetTargetFramework(x))]
        );

        // Assert
        Assert.Equal(Split(expectedGroups), result.Select(x => Assert.Single(x.Packages).Id));
        Assert.Equal(expectedGroups is "" ? [] : projectFrameworks, result.Select(x => x.TargetFramework));
    }

    [Theory]
    [InlineData("")]
    [InlineData("any")]
    public void GetNearestDependencySets_UnknownTargetFramework_AllowsPackageWithoutDependencies(string targetFrameworks)
    {
        // Arrange
        DependencySet[] dependencySets = [new("net462", [new PackageDependencyInfo("A")]), new("net8.0", [new PackageDependencyInfo("B")])];

        // Act
        var result = new TargetFrameworksResolver().GetNearestDependencySets(
            dependencySets,
            [.. Split(targetFrameworks).Select(x => new NugetTargetFramework(x))]
        );

        // Assert
        var dependencySet = Assert.Single(result);
        Assert.Equal(NugetTargetFramework.Any.TargetFramework, dependencySet.TargetFramework);
        Assert.Empty(dependencySet.Packages);
    }

    [Fact]
    public void GetNearestDependencySets_PackageWithoutGroups_SupportsEveryTargetFramework()
    {
        // Act
        var result = new TargetFrameworksResolver().GetNearestDependencySets(
            [],
            [new NugetTargetFramework("netstandard2.0"), new NugetTargetFramework("net10.0")]
        );

        // Assert
        Assert.Equal(["netstandard2.0", "net10.0"], result.Select(x => x.TargetFramework));
        Assert.All(result, x => Assert.Empty(x.Packages));
    }

    private static string[] Split(string value) => value.Split(';', System.StringSplitOptions.RemoveEmptyEntries);
}
