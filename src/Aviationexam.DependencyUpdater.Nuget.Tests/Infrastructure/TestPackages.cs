using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using System;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;

internal static class TestPackages
{
    public const string Net462 = "net462";
    public const string Net48 = "net48";
    public const string Net60 = "net6.0";
    public const string Net80 = "net8.0";
    public const string Net100 = "net10.0";
    public const string NetStandard20 = "netstandard2.0";

    public static Package Package(string name, int major, int minor, int patch) => new(
        name,
        new PackageVersion(new Version(major, minor, patch, 0), IsPrerelease: false, ReleaseLabels: [], NugetReleaseLabelComparer.Instance)
    );

    public static PackageDependencyInfo AtLeast(Package package) => new(package.Name, package.Version);

    public static PackageDependencyInfo Exactly(Package package) => new(package.Name, package.Version, MaxVersion: package.Version, IncludeMaxVersion: true);

    public static PackageDependencyInfo Below(Package package) => new(package.Name, MaxVersion: package.Version);

    public static PackageDependencyInfo AnyVersion(string packageName) => new(packageName);

    public static NugetDependency Uses(Package package, params string[] targetFrameworks) => new(
        new NugetFile("Directory.Packages.props", ENugetFileType.DirectoryPackagesProps),
        new NugetPackageVersion(package.Name, package.Version.GetSerializedVersion()),
        [.. targetFrameworks.Select(x => new NugetTargetFramework(x))]
    );
}
